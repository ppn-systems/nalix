// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Security;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    private const long FileSystemBlockSize = 4096L;

    private enum PreambleState
    {
        /// <summary>The preamble is cut short or zero-filled: the write that created it did not finish.</summary>
        Torn,

        /// <summary>The preamble is complete but fails validation, or the file cannot be decrypted at all.</summary>
        Invalid,

        /// <summary>The segment declares another log version; its frames cannot be judged.</summary>
        UnsupportedVersion,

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
            segHeader[7] != ChecksumAlgXxHash32)
        {
            return SegmentPreamble.Unusable(
                StorageFileIO.IsAllZero(file) ? PreambleState.Torn : PreambleState.Invalid,
                "has an invalid segment header");
        }

        if (segHeader[6] != LogVersion)
        {
            return SegmentPreamble.Unusable(
                PreambleState.UnsupportedVersion,
                $"declares log version {segHeader[6]} (supported: {LogVersion})");
        }

        if (BinaryPrimitives.ReadUInt64LittleEndian(segHeader.Slice(8, 8)) != seg.BaseLsn.Value)
        {
            return SegmentPreamble.Unusable(PreambleState.Invalid, "header base LSN does not match its file name");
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

    /// <summary>
    /// Opens a segment for recovery: bytes that an encrypted segment can no longer authenticate read as zeros, so the
    /// frame checksums decide what they mean for the log, exactly as for a plain segment.
    /// </summary>
    private IStorageFile OpenSegmentForRecovery(string fileName, bool writable)
    {
        IStorageFile file = _device.OpenFile(fileName, writable);
        if (file is CipherAppendLogFile cipherLog)
        {
            cipherLog.ReadsDamageAsZeros = true;
        }

        return file;
    }

    /// <summary>
    /// Reads the continuity anchor of <paramref name="segment"/>: the highest LSN framed in the log before it.
    /// </summary>
    private bool TryReadAnchor(SegmentRecord segment, out ulong anchorLsn)
    {
        anchorLsn = 0UL;
        try
        {
            using IStorageFile file = this.OpenSegmentForRecovery(segment.FileName, writable: false);
            SegmentPreamble preamble = this.ReadPreamble(file, segment);
            anchorLsn = preamble.PrevMaxLsn;
            return preamble.State == PreambleState.Valid;
        }
        catch (Exception ex) when (ex is DatabaseException or IOException)
        {
            // Unreadable here; the regular pass reports the damage itself.
            return false;
        }
    }

    /// <summary>
    /// Sets aside the leading segments that are kept only as a fallback for an older snapshot, because every commit in
    /// them is at or before <paramref name="afterLsn"/>. They are neither replayed nor verified. The proof is the anchor
    /// of any later segment, so damage in some of them does not matter.
    /// </summary>
    /// <returns>The index of the first segment that replay needs.</returns>
    private int SkipCoveredSegments(List<SegmentRecord> segments, LogSequenceNumber afterLsn, RescueRecorder? rescue)
    {
        int first = 0;
        while (first < segments.Count - 1 && segments[first].BaseLsn <= afterLsn)
        {
            first++;
        }

        ulong anchorLsn = 0UL;
        while (first > 0 && !(this.TryReadAnchor(segments[first], out anchorLsn) && anchorLsn <= afterLsn.Value))
        {
            first--;
        }

        for (int i = first - 1; i >= 0; i--)
        {
            segments[i].MaxLsn = new LogSequenceNumber(anchorLsn);
            segments[i].IsUnverified = true;
            segments[i].IsSealed = true;
            if (i > 0 && this.TryReadAnchor(segments[i], out ulong ownAnchorLsn))
            {
                anchorLsn = ownAnchorLsn;
            }
        }

        for (int i = 0; i < first; i++)
        {
            _segments.Add(segments[i]);
            rescue?.NoteCoveredSegment(segments[i].FileName);
        }

        return first;
    }

    /// <summary>
    /// Moves trailing segments that never held a commit from <paramref name="discovered"/> to <paramref name="emptyTail"/>,
    /// and hands back the open (writable) file and preamble of the last segment that does hold commits.
    /// </summary>
    /// <returns><see langword="true"/> when a rescue open had to leave out a newest segment it cannot decrypt.</returns>
    private bool SetAsideEmptyTailSegments(
        List<SegmentRecord> discovered,
        List<(SegmentRecord Segment, ulong AnchorLsn)> emptyTail,
        RescueRecorder? rescue,
        out IStorageFile? lastSegmentFile,
        out SegmentPreamble lastSegmentPreamble)
    {
        bool leftOutUnreadable = false;
        lastSegmentFile = null;
        lastSegmentPreamble = default;

        while (discovered.Count > 0)
        {
            SegmentRecord candidate = discovered[^1];
            IStorageFile? file = null;
            bool keepOpen = false;
            try
            {
                file = this.OpenSegmentForRecovery(candidate.FileName, writable: rescue is null);
                SegmentPreamble preamble = this.ReadPreamble(file, candidate);
                bool commitless;
                if (preamble.State == PreambleState.Valid)
                {
                    commitless = file.Length == preamble.End;
                }
                else
                {
                    // Commits are only written behind a preamble that is on the disk. So a cut during the creation leaves
                    // at most the bytes of one preamble, and a longer file without an intact one is damaged.
                    commitless = this.CanBeTornCreation(file, discovered) &&
                        StorageFileIO.IndexOf(file, 0L, file.Length, CommitMagic) < 0L;
                    if (commitless && preamble.State == PreambleState.UnsupportedVersion)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{candidate.FileName}' {preamble.Detail}.");
                    }
                }

                if (!commitless)
                {
                    lastSegmentFile = file;
                    lastSegmentPreamble = preamble;
                    keepOpen = true;
                    return leftOutUnreadable;
                }

                emptyTail.Add((candidate, preamble.PrevMaxLsn));
            }
            catch (Exception ex) when (rescue is not null && RescueRecorder.IsPassedOver(ex))
            {
                // Nothing in the file can be judged, so whether it held a commit stays unknown.
                rescue.RecordWalDamage(candidate.FileName, 0L, null, null, ex.Message, null);
                leftOutUnreadable = true;
            }
            finally
            {
                if (!keepOpen)
                {
                    file?.Dispose();
                }
            }

            discovered.RemoveAt(discovered.Count - 1);
        }

        return leftOutUnreadable;
    }

    /// <summary>
    /// Determines whether the last of <paramref name="segments"/>, whose start is not intact, is as short as a cut during
    /// its creation leaves it. The schema of the process that created it is the current one or, when it was changed since,
    /// normally that of the segment before.
    /// </summary>
    private bool CanBeTornCreation(IStorageFile file, List<SegmentRecord> segments)
    {
        long length = SegmentHeaderSize + SchemaFrameHeaderSize +
            WalSchemaDirectoryCodec.BuildPayload(_orderedTables, _schemaVersion, prevSegmentMaxLsn: 0UL).Length;
        if (segments.Count > 1)
        {
            using IStorageFile? previousFile = this.OpenSegment(segments[^2], out SegmentPreamble previous);
            length = Math.Max(length, previous.End);
        }

        CipherAppendLogFile? cipherLog = file as CipherAppendLogFile;
        if (file.Length <= length + (cipherLog?.RecordOverhead ?? 0))
        {
            return true;
        }

        // Nothing of the write arrived, only the size of the file, which a file system may have rounded up to a block.
        return cipherLog is null
            ? file.Length == FileSystemBlockSize && StorageFileIO.IsAllZero(file)
            : file.Length == FileSystemBlockSize - CipherAppendLogFile.AppendHeaderSize && cipherLog.IsUnwritten;
    }

    /// <summary>
    /// Deletes a segment that holds no acknowledged commit. The file is first emptied and flushed, so that if the deletion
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
