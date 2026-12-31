// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    private enum PreambleState
    {
        /// <summary>The preamble is cut short or zero-filled: the write that created it did not finish.</summary>
        Torn,

        /// <summary>The preamble is complete but fails validation.</summary>
        Invalid,

        /// <summary>The segment header and schema directory are intact.</summary>
        Valid,
    }

    private readonly struct SegmentPreamble(
        PreambleState state,
        string detail,
        long end,
        Dictionary<TableId, WalTableSchemaEntry>? schemas,
        int schemaVersion,
        ulong prevMaxLsn)
    {
        public PreambleState State { get; } = state;

        public string Detail { get; } = detail;

        public long End { get; } = end;

        public Dictionary<TableId, WalTableSchemaEntry>? Schemas { get; } = schemas;

        public int SchemaVersion { get; } = schemaVersion;

        public ulong PrevMaxLsn { get; } = prevMaxLsn;

        public static SegmentPreamble Unusable(PreambleState state, string detail)
            => new(state, detail, 0L, null, 0, 0UL);
    }

    private SegmentPreamble ReadPreamble(IStorageFile file, SegmentRecord seg)
    {
        Span<byte> segHeader = stackalloc byte[SegmentHeaderSize];
        Span<byte> schemaFrameHdr = stackalloc byte[SchemaFrameHeaderSize];
        long fileLength = file.Length;

        if (fileLength < SegmentHeaderSize)
        {
            return SegmentPreamble.Unusable(PreambleState.Torn, "has a truncated header");
        }

        if (file.ReadAt(0L, segHeader) != SegmentHeaderSize ||
            !segHeader[..6].SequenceEqual(SegmentMagic) ||
            segHeader[6] != LogVersion ||
            segHeader[7] != ChecksumAlgXxHash32)
        {
            return SegmentPreamble.Unusable(
                StorageFileIO.IsAllZero(file) ? PreambleState.Torn : PreambleState.Invalid,
                "has an invalid segment header");
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(segHeader.Slice(8, 8)) != seg.BaseLsn.Value)
        {
            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' header base LSN does not match its file name.");
        }

        if (fileLength < SegmentHeaderSize + SchemaFrameHeaderSize)
        {
            return SegmentPreamble.Unusable(PreambleState.Torn, "has a truncated schema directory header");
        }

        if (file.ReadAt(SegmentHeaderSize, schemaFrameHdr) != SchemaFrameHeaderSize)
        {
            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading schema directory header.");
        }

        int schemaPayloadLen = BinaryPrimitives.ReadInt32LittleEndian(schemaFrameHdr[..4]);
        uint invLen = BinaryPrimitives.ReadUInt32LittleEndian(schemaFrameHdr.Slice(4, 4));
        uint expectedSchemaHash = BinaryPrimitives.ReadUInt32LittleEndian(schemaFrameHdr.Slice(8, 4));
        if (schemaPayloadLen < 0 || unchecked((uint)schemaPayloadLen) != ~invLen)
        {
            return SegmentPreamble.Unusable(PreambleState.Invalid, "has a corrupted schema directory header");
        }

        long preambleEnd = SegmentHeaderSize + SchemaFrameHeaderSize + (long)schemaPayloadLen;
        if (fileLength < preambleEnd)
        {
            return SegmentPreamble.Unusable(PreambleState.Torn, "has a truncated schema directory payload");
        }

        byte[] schemaBuf = BufferLease.ByteArrayPool.Rent(schemaPayloadLen);
        try
        {
            Span<byte> payload = schemaBuf.AsSpan(0, schemaPayloadLen);
            if (file.ReadAt(SegmentHeaderSize + SchemaFrameHeaderSize, payload) != schemaPayloadLen)
            {
                throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading schema directory payload.");
            }

            if (XxHash32.Compute(payload) != expectedSchemaHash)
            {
                return SegmentPreamble.Unusable(PreambleState.Invalid, "schema directory checksum mismatch");
            }

            Dictionary<TableId, WalTableSchemaEntry> schemas = WalSchemaDirectoryCodec.Parse(
                payload,
                seg.FileName,
                out int schemaVersion,
                out ulong prevMaxLsn);

            if (schemaVersion > _schemaVersion)
            {
                throw new DatabaseSchemaMismatchException(
                    $"WAL segment '{seg.FileName}' was written by schema version {schemaVersion}, which is newer than the current application schema version {_schemaVersion}.");
            }

            return new SegmentPreamble(PreambleState.Valid, string.Empty, preambleEnd, schemas, schemaVersion, prevMaxLsn);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(schemaBuf);
        }
    }

    private bool TryReadSegmentPrevMaxLsn(SegmentRecord seg, out ulong prevMaxLsn)
    {
        using IStorageFile file = _device.OpenFile(seg.FileName, writable: false);
        SegmentPreamble preamble = this.ReadPreamble(file, seg);
        prevMaxLsn = preamble.PrevMaxLsn;
        return preamble.State == PreambleState.Valid;
    }

    /// <summary>
    /// Reads the continuity anchor of <c>segments[index]</c>: the highest LSN framed in the segment before it.
    /// </summary>
    private bool TryGetFollowingSegmentAnchor(
        List<SegmentRecord> segments,
        int index,
        in SegmentPreamble lastSegmentPreamble,
        out ulong anchorLsn)
    {
        if (index == segments.Count - 1)
        {
            anchorLsn = lastSegmentPreamble.PrevMaxLsn;
            return true;
        }

        try
        {
            return this.TryReadSegmentPrevMaxLsn(segments[index], out anchorLsn);
        }
        catch (Exception ex) when (ex is DatabaseException or IOException)
        {
            // Unreadable here: do not skip the segment; the regular pass reports the damage itself.
            anchorLsn = 0UL;
            return false;
        }
    }

    /// <summary>
    /// Moves trailing segments that never held a commit from <paramref name="discovered"/> to <paramref name="emptyTail"/>,
    /// and hands back the open (writable) file and preamble of the last segment that does hold commits.
    /// </summary>
    private void SetAsideEmptyTailSegments(
        List<SegmentRecord> discovered,
        List<SegmentRecord> emptyTail,
        List<SegmentPreamble> emptyTailPreambles,
        bool readOnly,
        out IStorageFile? lastSegmentFile,
        out SegmentPreamble lastSegmentPreamble)
    {
        lastSegmentFile = null;
        lastSegmentPreamble = default;

        while (discovered.Count > 0)
        {
            SegmentRecord candidate = discovered[^1];
            IStorageFile file = _device.OpenFile(candidate.FileName, writable: !readOnly);
            bool keepOpen = false;
            try
            {
                SegmentPreamble preamble = this.ReadPreamble(file, candidate);
                bool commitless;
                if (preamble.State == PreambleState.Valid)
                {
                    commitless = file.Length == preamble.End;
                }
                else
                {
                    // A damaged preamble is only forgiven when no commit can be found anywhere in the file.
                    if (ScanForwardForValidPlainFrame(file, 0L, file.Length, out bool foundCommit, out _, out _) && foundCommit)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{candidate.FileName}' {preamble.Detail}.");
                    }

                    commitless = true;
                }

                if (!commitless)
                {
                    lastSegmentFile = file;
                    lastSegmentPreamble = preamble;
                    keepOpen = true;
                    return;
                }

                emptyTail.Add(candidate);
                emptyTailPreambles.Add(preamble);
                discovered.RemoveAt(discovered.Count - 1);
            }
            finally
            {
                if (!keepOpen)
                {
                    file.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Deletes a segment that holds no commit. The file is first emptied and flushed, so that if the deletion
    /// itself does not reach the disk the segment comes back as a zero-length file that recovery ignores.
    /// </summary>
    private void DeleteSegmentFiles(string fileName)
    {
        if (_device.FileExists(fileName))
        {
            using IStorageFile file = _device.OpenFile(fileName, writable: true);
            file.SetLength(0L);
            file.Flush(flushToDisk: true);
        }

        _device.DeleteFile(fileName);
        _device.DeleteFile(WalSegmentIndex.GetIndexFileName(fileName));
    }

    private void FlushRecoveredTail(SegmentRecord last)
    {
        if (_activeFile is not null)
        {
            _activeFile.Flush(flushToDisk: true);
            return;
        }

        using IStorageFile tail = _device.OpenFile(last.FileName, writable: true);
        tail.Flush(flushToDisk: true);
    }
}
