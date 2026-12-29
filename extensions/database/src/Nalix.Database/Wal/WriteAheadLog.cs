// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Contracts.Replication;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Wal;

internal readonly struct WalOperation(TableId tableId, ReplicationAction action, byte[] rowWireBytes)
{
    public readonly TableId TableId = tableId;
    public readonly ReplicationAction Action = action;
    public readonly byte[] RowWireBytes = rowWireBytes;
}

internal readonly struct WalReplayedCommit(
    LogSequenceNumber lsn,
    long timestampUnixMs,
    IReadOnlyList<WalOperation> operations)
{
    public readonly LogSequenceNumber Lsn = lsn;
    public readonly long TimestampUnixMs = timestampUnixMs;
    public readonly IReadOnlyList<WalOperation> Operations = operations;
}

/// <summary>
/// Segmented, checksummed Write-Ahead Log (WAL) with torn-write recovery and segment pruning.
/// </summary>
internal sealed class WriteAheadLog : IDisposable
{
    private const int SegmentHeaderSize = 16;
    private const int CommitHeaderSize = 28;
    private const byte LogVersion = 1;
    private const byte ChecksumAlgXxHash32 = 1;

    private static ReadOnlySpan<byte> SegmentMagic => "NLXWAL"u8;

    private readonly IStorageDevice _device;
    private readonly long _maxSegmentBytes;
    private readonly List<SegmentRecord> _segments = [];
    private IStorageFile? _activeFile;
    private long _activeWriteOffset;
    private LogSequenceNumber _activeMaxLsn;
    private bool _disposed;

    private sealed class SegmentRecord(string fileName, LogSequenceNumber baseLsn, LogSequenceNumber maxLsn)
    {
        public readonly string FileName = fileName;
        public readonly LogSequenceNumber BaseLsn = baseLsn;
        public LogSequenceNumber MaxLsn = maxLsn;
    }

    public WriteAheadLog(IStorageDevice device, long maxSegmentBytes)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegmentBytes, 4096L);

        _device = device;
        _maxSegmentBytes = maxSegmentBytes;
    }

    public void ReplayFrom(LogSequenceNumber afterLsn, Action<WalReplayedCommit> onCommit)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(onCommit);

        _segments.Clear();
        _activeFile?.Dispose();
        _activeFile = null;
        _activeWriteOffset = 0L;
        _activeMaxLsn = afterLsn;

        List<SegmentRecord> discovered = this.DISCOVER_SEGMENTS();
        if (discovered.Count == 0)
        {
            return;
        }

        Span<byte> segHeader = stackalloc byte[SegmentHeaderSize];
        Span<byte> frameHdr = stackalloc byte[CommitHeaderSize];

        for (int s = 0; s < discovered.Count; s++)
        {
            bool isLastSegment = s == discovered.Count - 1;
            SegmentRecord seg = discovered[s];
            using IStorageFile file = _device.OpenFile(seg.FileName, writable: isLastSegment);

            long fileLength = file.Length;
            if (fileLength < SegmentHeaderSize)
            {
                if (isLastSegment && fileLength == 0L)
                {
                    _segments.Add(seg);
                    continue;
                }

                throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has a truncated header.");
            }

            int headerRead = file.ReadAt(0L, segHeader);
            if (headerRead != SegmentHeaderSize ||
                !segHeader[..6].SequenceEqual(SegmentMagic) ||
                segHeader[6] != LogVersion ||
                segHeader[7] != ChecksumAlgXxHash32)
            {
                throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has an invalid segment header.");
            }

            long cursor = SegmentHeaderSize;

            while (cursor < fileLength)
            {
                long remaining = fileLength - cursor;
                if (remaining < CommitHeaderSize)
                {
                    if (isLastSegment)
                    {
                        file.SetLength(cursor);
                        file.Flush(flushToDisk: true);
                        fileLength = cursor;
                        break;
                    }

                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' contains a truncated commit header.");
                }

                int readHdr = file.ReadAt(cursor, frameHdr);
                if (readHdr != CommitHeaderSize)
                {
                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading commit header.");
                }

                ulong lsnVal = BinaryPrimitives.ReadUInt64LittleEndian(frameHdr[..8]);
                long ts = BinaryPrimitives.ReadInt64LittleEndian(frameHdr.Slice(8, 8));
                uint opCount = BinaryPrimitives.ReadUInt32LittleEndian(frameHdr.Slice(16, 4));
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(frameHdr.Slice(20, 4));
                uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(frameHdr.Slice(24, 4));

                if (payloadLen < 0 || cursor + CommitHeaderSize + payloadLen > fileLength)
                {
                    if (isLastSegment)
                    {
                        file.SetLength(cursor);
                        file.Flush(flushToDisk: true);
                        fileLength = cursor;
                        break;
                    }

                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' contains a truncated commit payload.");
                }

                int totalFrameBytes = CommitHeaderSize + payloadLen;
                byte[] frameBuf = ArrayPool<byte>.Shared.Rent(totalFrameBytes);
                try
                {
                    int readTotal = file.ReadAt(cursor, frameBuf.AsSpan(0, totalFrameBytes));
                    if (readTotal != totalFrameBytes)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading commit frame.");
                    }

                    frameBuf.AsSpan(24, 4).Clear();
                    uint actualHash = XxHash32.Compute(frameBuf.AsSpan(0, totalFrameBytes));
                    if (actualHash != expectedHash)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' checksum mismatch at LSN {lsnVal}.");
                    }

                    LogSequenceNumber commitLsn = new(lsnVal);
                    if (commitLsn > seg.MaxLsn)
                    {
                        seg.MaxLsn = commitLsn;
                    }

                    if (commitLsn > afterLsn)
                    {
                        List<WalOperation> ops = DECODE_OPERATIONS(frameBuf.AsSpan(CommitHeaderSize, payloadLen), opCount);
                        onCommit(new WalReplayedCommit(commitLsn, ts, ops));
                    }

                    cursor += totalFrameBytes;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frameBuf);
                }
            }

            _segments.Add(seg);
            if (isLastSegment)
            {
                _activeWriteOffset = fileLength;
                _activeMaxLsn = seg.MaxLsn > afterLsn ? seg.MaxLsn : afterLsn;
            }
        }

        if (_segments.Count > 0)
        {
            SegmentRecord last = _segments[^1];
            _activeFile = _device.OpenFile(last.FileName, writable: true);
        }
    }

    public void AppendCommit(
        LogSequenceNumber lsn,
        long timestampUnixMs,
        IReadOnlyList<ChangeSetEntry> entries)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entries);

        int payloadLen = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            payloadLen += 9 + entries[i].RowWireBytes.Length;
        }

        int totalFrameBytes = CommitHeaderSize + payloadLen;
        this.ENSURE_ACTIVE_SEGMENT(lsn, totalFrameBytes);

        byte[] frameBuf = ArrayPool<byte>.Shared.Rent(totalFrameBytes);
        try
        {
            Span<byte> frame = frameBuf.AsSpan(0, totalFrameBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(frame[..8], lsn.Value);
            BinaryPrimitives.WriteInt64LittleEndian(frame.Slice(8, 8), timestampUnixMs);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(16, 4), (uint)entries.Count);
            BinaryPrimitives.WriteInt32LittleEndian(frame.Slice(20, 4), payloadLen);
            frame.Slice(24, 4).Clear();

            int offset = CommitHeaderSize;
            for (int i = 0; i < entries.Count; i++)
            {
                ChangeSetEntry entry = entries[i];
                BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(offset, 4), entry.TableId.Value);
                frame[offset + 4] = (byte)entry.Action;
                BinaryPrimitives.WriteInt32LittleEndian(frame.Slice(offset + 5, 4), entry.RowWireBytes.Length);
                entry.RowWireBytes.Span.CopyTo(frame.Slice(offset + 9, entry.RowWireBytes.Length));
                offset += 9 + entry.RowWireBytes.Length;
            }

            uint hash = XxHash32.Compute(frame);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(24, 4), hash);

            _activeFile!.WriteAt(_activeWriteOffset, frame);
            _activeFile.Flush(flushToDisk: true);
            _activeWriteOffset += totalFrameBytes;
            _activeMaxLsn = lsn;
            _segments[^1].MaxLsn = lsn;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frameBuf);
        }
    }

    public int PruneSegmentsBefore(LogSequenceNumber snapshotLsn)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int removed = 0;
        // Never delete the currently active (last) segment.
        for (int i = _segments.Count - 2; i >= 0; i--)
        {
            SegmentRecord seg = _segments[i];
            if (seg.MaxLsn <= snapshotLsn)
            {
                _device.DeleteFile(seg.FileName);
                _segments.RemoveAt(i);
                removed++;
            }
        }

        return removed;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _activeFile?.Dispose();
        _activeFile = null;
    }

    private void ENSURE_ACTIVE_SEGMENT(LogSequenceNumber lsn, int nextFrameBytes)
    {
        if (_activeFile is not null && _activeWriteOffset + nextFrameBytes <= _maxSegmentBytes)
        {
            return;
        }

        _activeFile?.Dispose();
        _activeFile = null;

        string fileName = string.Format(CultureInfo.InvariantCulture, "wal_{0:D20}.seg", lsn.Value);
        IStorageFile file = _device.OpenFile(fileName, writable: true, truncate: true);

        Span<byte> hdr = stackalloc byte[SegmentHeaderSize];
        SegmentMagic.CopyTo(hdr[..6]);
        hdr[6] = LogVersion;
        hdr[7] = ChecksumAlgXxHash32;
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), lsn.Value);

        file.WriteAt(0L, hdr);
        file.Flush(flushToDisk: true);

        _activeFile = file;
        _activeWriteOffset = SegmentHeaderSize;
        _activeMaxLsn = lsn;
        _segments.Add(new SegmentRecord(fileName, lsn, lsn));
    }

    private List<SegmentRecord> DISCOVER_SEGMENTS()
    {
        IReadOnlyList<string> files = _device.ListFiles();
        List<SegmentRecord> result = [];

        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (name.StartsWith("wal_", StringComparison.Ordinal) &&
                name.EndsWith(".seg", StringComparison.Ordinal) &&
                name.Length == 28 &&
                ulong.TryParse(name.AsSpan(4, 20), NumberStyles.None, CultureInfo.InvariantCulture, out ulong baseLsn))
            {
                result.Add(new SegmentRecord(name, new LogSequenceNumber(baseLsn), new LogSequenceNumber(baseLsn)));
            }
        }

        result.Sort(static (a, b) => a.BaseLsn.CompareTo(b.BaseLsn));
        return result;
    }

    private static List<WalOperation> DECODE_OPERATIONS(ReadOnlySpan<byte> payload, uint opCount)
    {
        List<WalOperation> ops = new((int)opCount);
        int offset = 0;

        for (uint i = 0; i < opCount; i++)
        {
            if (offset + 9 > payload.Length)
            {
                throw new DatabaseCorruptionException("WAL operation header exceeds commit payload length.");
            }

            uint tableId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset, 4));
            ReplicationAction action = (ReplicationAction)payload[offset + 4];
            int rowLen = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(offset + 5, 4));
            offset += 9;

            if (rowLen < 0 || offset + rowLen > payload.Length)
            {
                throw new DatabaseCorruptionException("WAL operation row payload exceeds commit payload length.");
            }

            byte[] rowBytes = payload.Slice(offset, rowLen).ToArray();
            offset += rowLen;
            ops.Add(new WalOperation(new TableId(tableId), action, rowBytes));
        }

        return ops;
    }
}
