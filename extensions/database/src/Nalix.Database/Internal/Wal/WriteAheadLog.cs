// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Options;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

/// <summary>
/// Segmented, checksummed Write-Ahead Log (WAL) reusing Nalix's <see cref="BufferLease.ByteArrayPool"/>,
/// <see cref="ChangeBatchFormat"/>, <see cref="DataWriter"/>, <see cref="DataReader"/>, and <see cref="XxHash32"/>,
/// with embedded table schema directories for crash-safe WAL schema evolution.
/// </summary>
internal sealed class WriteAheadLog : IDisposable
{
    private const int SegmentHeaderSize = 16;
    private const int SchemaFrameHeaderSize = 12;
    private const int CommitHeaderSize = 28;
    private const byte LogVersion = 1;
    private const byte ChecksumAlgXxHash32 = 1;

    private static ReadOnlySpan<byte> SegmentMagic => "NLXWAL"u8;

    private readonly IStorageDevice _device;
    private readonly long _maxSegmentBytes;
    private readonly WalSyncMode _syncMode;
    private readonly IReadOnlyList<ITableStorage> _orderedTables;
    private readonly List<SegmentRecord> _segments = [];
    private byte[] _writeBuffer;
    private int _bufferedCount;
    private IStorageFile? _activeFile;
    private long _activeWriteOffset;
    private LogSequenceNumber _activeMaxLsn;
    private bool _disposed;

    private sealed class SegmentRecord(string fileName, LogSequenceNumber baseLsn, LogSequenceNumber maxLsn)
    {
        public readonly string FileName = fileName;
        public readonly LogSequenceNumber BaseLsn = baseLsn;
        public LogSequenceNumber MaxLsn = maxLsn;
        public WalSegmentIndex Index = new(baseLsn);
    }

    public int BufferedBytes => _bufferedCount;

    public LogSequenceNumber EarliestSegmentBaseLsn
        => _segments.Count > 0 ? _segments[0].BaseLsn : LogSequenceNumber.Zero;

    public WriteAheadLog(
        IStorageDevice device,
        long maxSegmentBytes,
        int writeBufferBytes,
        WalSyncMode syncMode,
        IReadOnlyList<ITableStorage> orderedTables)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(orderedTables);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegmentBytes, 4096L);
        ArgumentOutOfRangeException.ThrowIfLessThan(writeBufferBytes, 4096);

        _device = device;
        _maxSegmentBytes = maxSegmentBytes;
        _syncMode = syncMode;
        _orderedTables = orderedTables;
        _writeBuffer = syncMode == WalSyncMode.Disabled
            ? []
            : BufferLease.ByteArrayPool.Rent(writeBufferBytes);
    }

    public WalSavepoint CaptureSavepoint()
        => new(
            _segments.Count,
            _activeWriteOffset,
            _bufferedCount,
            _activeMaxLsn,
            _segments.Count > 0 ? _segments[^1].Index.Count : 0);

    public void RollbackToSavepoint(WalSavepoint savepoint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (_segments.Count > savepoint.SegmentCount)
        {
            int lastIdx = _segments.Count - 1;
            SegmentRecord seg = _segments[lastIdx];
            _activeFile?.Dispose();
            _activeFile = null;
            _device.DeleteFile(seg.FileName);
            _device.DeleteFile(WalSegmentIndex.GetIndexFileName(seg.FileName));
            _segments.RemoveAt(lastIdx);
        }

        if (_segments.Count > 0)
        {
            SegmentRecord last = _segments[^1];
            _activeFile ??= _device.OpenFile(last.FileName, writable: true);
            if (_activeFile.Length != savepoint.ActiveWriteOffset)
            {
                _activeFile.SetLength(savepoint.ActiveWriteOffset);
            }

            last.MaxLsn = savepoint.ActiveMaxLsn;
            last.Index.TruncateToCount(savepoint.ActiveIndexEntryCount, _device, last.FileName);
        }
        else
        {
            _activeFile?.Dispose();
            _activeFile = null;
        }

        _activeWriteOffset = savepoint.ActiveWriteOffset;
        _bufferedCount = savepoint.BufferedCount;
        _activeMaxLsn = savepoint.ActiveMaxLsn;
    }

    public void ReplayFrom(LogSequenceNumber afterLsn, Action<LogSequenceNumber> onCommitLsn, WalOperationCallback onOperation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(onCommitLsn);
        ArgumentNullException.ThrowIfNull(onOperation);

        _segments.Clear();
        _activeFile?.Dispose();
        _activeFile = null;
        _activeWriteOffset = 0L;
        _activeMaxLsn = afterLsn;
        _bufferedCount = 0;

        List<SegmentRecord> discovered = this.DiscoverSegments();
        if (discovered.Count == 0)
        {
            return;
        }

        Span<byte> segHeader = stackalloc byte[SegmentHeaderSize];
        Span<byte> schemaFrameHdr = stackalloc byte[SchemaFrameHeaderSize];
        Span<byte> frameHdr = stackalloc byte[CommitHeaderSize];

        for (int s = 0; s < discovered.Count; s++)
        {
            bool isLastSegment = s == discovered.Count - 1;
            SegmentRecord seg = discovered[s];
            Dictionary<TableId, WalTableSchemaEntry>? segmentSchemas = null;
            long fileLength;
            bool deleteEmptyTornSegment = false;

            using (IStorageFile file = _device.OpenFile(seg.FileName, writable: isLastSegment))
            {
                fileLength = file.Length;
                long cursor = SegmentHeaderSize;
                if (fileLength < SegmentHeaderSize)
                {
                    if (!isLastSegment)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has a truncated header.");
                    }

                    deleteEmptyTornSegment = true;
                }
                else
                {
                    int headerRead = file.ReadAt(0L, segHeader);
                    if (headerRead != SegmentHeaderSize ||
                        !segHeader[..6].SequenceEqual(SegmentMagic) ||
                        segHeader[6] != LogVersion ||
                        segHeader[7] != ChecksumAlgXxHash32)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has an invalid segment header.");
                    }

                    if (fileLength < SegmentHeaderSize + SchemaFrameHeaderSize)
                    {
                        if (isLastSegment)
                        {
                            deleteEmptyTornSegment = true;
                        }
                        else
                        {
                            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has a truncated schema directory header.");
                        }
                    }
                    else
                    {
                        int hdrRead = file.ReadAt(cursor, schemaFrameHdr);
                        if (hdrRead != SchemaFrameHeaderSize)
                        {
                            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading schema directory header.");
                        }

                        int schemaPayloadLen = BinaryPrimitives.ReadInt32LittleEndian(schemaFrameHdr[..4]);
                        uint invLen = BinaryPrimitives.ReadUInt32LittleEndian(schemaFrameHdr.Slice(4, 4));
                        uint expectedSchemaHash = BinaryPrimitives.ReadUInt32LittleEndian(schemaFrameHdr.Slice(8, 4));

                        if (schemaPayloadLen < 0 || unchecked((uint)schemaPayloadLen) != ~invLen)
                        {
                            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has a corrupted schema directory header.");
                        }

                        if (fileLength < SegmentHeaderSize + SchemaFrameHeaderSize + schemaPayloadLen)
                        {
                            if (isLastSegment)
                            {
                                deleteEmptyTornSegment = true;
                            }
                            else
                            {
                                throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has a truncated schema directory payload.");
                            }
                        }
                        else
                        {
                            byte[] schemaBuf = BufferLease.ByteArrayPool.Rent(schemaPayloadLen);
                            try
                            {
                                int payloadRead = file.ReadAt(cursor + SchemaFrameHeaderSize, schemaBuf.AsSpan(0, schemaPayloadLen));
                                if (payloadRead != schemaPayloadLen)
                                {
                                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading schema directory payload.");
                                }

                                uint actualSchemaHash = XxHash32.Compute(schemaBuf.AsSpan(0, schemaPayloadLen));
                                if (actualSchemaHash != expectedSchemaHash)
                                {
                                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' schema directory checksum mismatch.");
                                }

                                segmentSchemas = WalSchemaDirectoryCodec.Parse(schemaBuf.AsSpan(0, schemaPayloadLen), seg.FileName);
                            }
                            finally
                            {
                                BufferLease.ByteArrayPool.Return(schemaBuf);
                            }

                            cursor += SchemaFrameHeaderSize + schemaPayloadLen;
                        }
                    }

                }

                if (!deleteEmptyTornSegment)
                {
                    if (WalSegmentIndex.TryLoad(_device, seg.FileName, seg.BaseLsn, fileLength, out WalSegmentIndex? loadedIdx) &&
                        loadedIdx is not null &&
                        this.IsIndexCompleteForSegment(file, loadedIdx, cursor, fileLength, frameHdr))
                    {
                        seg.Index = loadedIdx;
                        seg.MaxLsn = loadedIdx.MaxLsn;
                        int startEntry = loadedIdx.FindFirstEntryAfter(afterLsn);
                        cursor = startEntry >= 0 ? loadedIdx[startEntry].ByteOffset : fileLength;
                    }
                    else
                    {
                        seg.Index = new WalSegmentIndex(seg.BaseLsn);
                    }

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
                        byte[] frameBuf = BufferLease.ByteArrayPool.Rent(totalFrameBytes);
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

                            if (seg.Index.Count == 0 || seg.Index[^1].Lsn < lsnVal)
                            {
                                seg.Index.Append(lsnVal, cursor);
                            }

                            if (commitLsn > afterLsn)
                            {
                                ReadOnlySpan<byte> payloadSpan = frameBuf.AsSpan(CommitHeaderSize, payloadLen);
                                DataReader payloadReader = new(payloadSpan);
                                uint decoded = 0U;
                                while (ChangeBatchFormat.TryReadEntrySpan(
                                    ref payloadReader,
                                    payloadSpan,
                                    out TableId tableId,
                                    out ChangeAction action,
                                    out ReadOnlySpan<byte> rowBytes))
                                {
                                    if (segmentSchemas is null ||
                                        !segmentSchemas.TryGetValue(tableId, out WalTableSchemaEntry entry))
                                    {
                                        throw new DatabaseCorruptionException(
                                            $"WAL segment '{seg.FileName}' references unknown table {tableId.Value} at LSN {lsnVal}.");
                                    }

                                    onOperation(tableId, action, rowBytes, entry.SchemaHash, entry.Columns);
                                    decoded++;
                                }

                                if (decoded != opCount)
                                {
                                    throw new DatabaseCorruptionException($"WAL commit LSN {lsnVal} operation count mismatch.");
                                }

                                onCommitLsn(commitLsn);
                            }

                            cursor += totalFrameBytes;
                        }
                        finally
                        {
                            BufferLease.ByteArrayPool.Return(frameBuf);
                        }
                    }
                }
            }

            if (deleteEmptyTornSegment)
            {
                _device.DeleteFile(seg.FileName);
                _device.DeleteFile(WalSegmentIndex.GetIndexFileName(seg.FileName));
                continue;
            }

            if (seg.Index.Count > 0)
            {
                seg.Index.FlushToDevice(_device, seg.FileName, flushToDisk: false);
            }

            _segments.Add(seg);
        }

        if (_segments.Count > 0)
        {
            SegmentRecord last = _segments[^1];
            _activeFile = _device.OpenFile(last.FileName, writable: true);
            _activeWriteOffset = _activeFile.Length;
            _activeMaxLsn = last.MaxLsn > afterLsn ? last.MaxLsn : afterLsn;
        }
    }

    public void AppendCommit(
        LogSequenceNumber lsn,
        long timestampUnixMs,
        ReadOnlySpan<ChangeLog.ChangeRecord> records,
        int walOpCount,
        int payloadLen,
        bool deferDiskFlush = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_syncMode == WalSyncMode.Disabled)
        {
            return;
        }

        int totalFrameBytes = CommitHeaderSize + payloadLen;
        bool useBuffer = _syncMode == WalSyncMode.Buffered || deferDiskFlush;

        if (useBuffer)
        {
            if (_bufferedCount > 0 && _bufferedCount + totalFrameBytes > _writeBuffer.Length)
            {
                this.FlushBufferInternal(flushToDisk: false);
            }

            this.EnsureActiveSegment(lsn, totalFrameBytes);

            if (totalFrameBytes <= _writeBuffer.Length)
            {
                long frameOffset = _activeWriteOffset + _bufferedCount;
                Span<byte> target = _writeBuffer.AsSpan(_bufferedCount, totalFrameBytes);
                WriteFrame(target, lsn, timestampUnixMs, records, walOpCount, payloadLen);
                _bufferedCount += totalFrameBytes;
                _activeMaxLsn = lsn;
                _segments[^1].MaxLsn = lsn;
                _segments[^1].Index.Append(lsn.Value, frameOffset);
                return;
            }
        }
        else
        {
            this.EnsureActiveSegment(lsn, totalFrameBytes);
        }

        byte[] frameBuf = BufferLease.ByteArrayPool.Rent(totalFrameBytes);
        try
        {
            long frameOffset = _activeWriteOffset;
            Span<byte> frame = frameBuf.AsSpan(0, totalFrameBytes);
            WriteFrame(frame, lsn, timestampUnixMs, records, walOpCount, payloadLen);
            _activeFile!.WriteAt(_activeWriteOffset, frame);
            if (_syncMode == WalSyncMode.FlushPerCommit && !deferDiskFlush)
            {
                _activeFile.Flush(flushToDisk: true);
            }

            _activeWriteOffset += totalFrameBytes;
            _activeMaxLsn = lsn;
            _segments[^1].MaxLsn = lsn;
            _segments[^1].Index.Append(lsn.Value, frameOffset);
            if (_syncMode == WalSyncMode.FlushPerCommit && !deferDiskFlush)
            {
                _segments[^1].Index.FlushToDevice(_device, _segments[^1].FileName, flushToDisk: true);
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(frameBuf);
        }
    }

    public void Flush(bool flushToDisk = true)
    {
        if (_disposed || _syncMode == WalSyncMode.Disabled)
        {
            return;
        }

        this.FlushBufferInternal(flushToDisk);
    }

    public int PruneSegmentsBefore(LogSequenceNumber snapshotLsn)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int removed = 0;
        for (int i = _segments.Count - 2; i >= 0; i--)
        {
            SegmentRecord seg = _segments[i];
            if (seg.MaxLsn <= snapshotLsn)
            {
                _device.DeleteFile(seg.FileName);
                _device.DeleteFile(WalSegmentIndex.GetIndexFileName(seg.FileName));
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

        try
        {
            this.FlushBufferInternal(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Best-effort flush on teardown; avoid throwing from Dispose.
        }

        _disposed = true;
        _activeFile?.Dispose();
        _activeFile = null;

        if (_writeBuffer.Length > 0)
        {
            BufferLease.ByteArrayPool.Return(_writeBuffer);
            _writeBuffer = [];
        }
    }

    private void FlushBufferInternal(bool flushToDisk)
    {
        if (_bufferedCount > 0 && _activeFile is not null)
        {
            _activeFile.WriteAt(_activeWriteOffset, _writeBuffer.AsSpan(0, _bufferedCount));
            _activeWriteOffset += _bufferedCount;
            _bufferedCount = 0;
        }

        if (flushToDisk && _activeFile is not null)
        {
            _activeFile.Flush(flushToDisk: true);
        }

        if (_segments.Count > 0)
        {
            _segments[^1].Index.FlushToDevice(_device, _segments[^1].FileName, flushToDisk);
        }
    }

    public int StreamCommitsFrom(LogSequenceNumber afterLsn, WalCommitReplayCallback callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(callback);

        if (_syncMode == WalSyncMode.Disabled || _segments.Count == 0)
        {
            return 0;
        }

        this.FlushBufferInternal(flushToDisk: false);

        int replayed = 0;
        Span<byte> hdr = stackalloc byte[CommitHeaderSize];
        for (int s = 0; s < _segments.Count; s++)
        {
            SegmentRecord seg = _segments[s];
            if (seg.MaxLsn <= afterLsn || seg.Index.Count == 0)
            {
                continue;
            }

            int startIdx = seg.Index.FindFirstEntryAfter(afterLsn);
            if (startIdx < 0)
            {
                continue;
            }

            using IStorageFile file = _device.OpenFile(seg.FileName, writable: false);
            for (int e = startIdx; e < seg.Index.Count; e++)
            {
                WalIndexEntry entry = seg.Index[e];
                if (file.ReadAt(entry.ByteOffset, hdr) != CommitHeaderSize)
                {
                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading indexed commit header.");
                }

                ulong lsnVal = BinaryPrimitives.ReadUInt64LittleEndian(hdr[..8]);
                long tsUnixMs = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(8, 8));
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(20, 4));
                uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(24, 4));
                int totalBytes = CommitHeaderSize + payloadLen;

                byte[] frameBuf = BufferLease.ByteArrayPool.Rent(totalBytes);
                try
                {
                    if (file.ReadAt(entry.ByteOffset, frameBuf.AsSpan(0, totalBytes)) != totalBytes)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading indexed commit payload.");
                    }

                    frameBuf.AsSpan(24, 4).Clear();
                    if (XxHash32.Compute(frameBuf.AsSpan(0, totalBytes)) != expectedHash)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' checksum mismatch at LSN {lsnVal}.");
                    }

                    callback(new LogSequenceNumber(lsnVal), tsUnixMs, frameBuf.AsSpan(CommitHeaderSize, payloadLen));
                    replayed++;
                }
                finally
                {
                    BufferLease.ByteArrayPool.Return(frameBuf);
                }
            }
        }

        return replayed;
    }

    private bool IsIndexCompleteForSegment(
        IStorageFile file,
        WalSegmentIndex index,
        long preambleEnd,
        long fileLength,
        Span<byte> frameHdr)
    {
        if (index.Count == 0)
        {
            return preambleEnd == fileLength;
        }

        WalIndexEntry last = index[^1];
        if (last.ByteOffset < preambleEnd || last.ByteOffset + CommitHeaderSize > fileLength)
        {
            return false;
        }

        if (file.ReadAt(last.ByteOffset, frameHdr) != CommitHeaderSize)
        {
            return false;
        }

        ulong lsnVal = BinaryPrimitives.ReadUInt64LittleEndian(frameHdr[..8]);
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(frameHdr.Slice(20, 4));
        return lsnVal == last.Lsn &&
               payloadLen >= 0 &&
               last.ByteOffset + CommitHeaderSize + payloadLen == fileLength;
    }

    private void EnsureActiveSegment(LogSequenceNumber lsn, int nextFrameBytes)
    {
        if (_activeFile is not null &&
            _activeWriteOffset + _bufferedCount + nextFrameBytes <= _maxSegmentBytes)
        {
            return;
        }

        this.FlushBufferInternal(flushToDisk: true);
        _activeFile?.Dispose();
        _activeFile = null;

        string fileName = string.Format(CultureInfo.InvariantCulture, "wal_{0:D20}.seg", lsn.Value);
        byte[] schemaPayload = WalSchemaDirectoryCodec.BuildPayload(_orderedTables);
        int preambleBytes = SegmentHeaderSize + SchemaFrameHeaderSize + schemaPayload.Length;

        IStorageFile file = _device.OpenFile(fileName, writable: true, truncate: true);
        byte[] preambleBuf = BufferLease.ByteArrayPool.Rent(preambleBytes);
        try
        {
            Span<byte> hdr = preambleBuf.AsSpan(0, SegmentHeaderSize);
            SegmentMagic.CopyTo(hdr[..6]);
            hdr[6] = LogVersion;
            hdr[7] = ChecksumAlgXxHash32;
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), lsn.Value);

            Span<byte> schemaHdr = preambleBuf.AsSpan(SegmentHeaderSize, SchemaFrameHeaderSize);
            BinaryPrimitives.WriteInt32LittleEndian(schemaHdr[..4], schemaPayload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(schemaHdr.Slice(4, 4), ~unchecked((uint)schemaPayload.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(schemaHdr.Slice(8, 4), XxHash32.Compute(schemaPayload));

            if (schemaPayload.Length > 0)
            {
                schemaPayload.AsSpan().CopyTo(preambleBuf.AsSpan(SegmentHeaderSize + SchemaFrameHeaderSize));
            }

            file.WriteAt(0L, preambleBuf.AsSpan(0, preambleBytes));
            file.Flush(flushToDisk: true);
        }
        catch
        {
            file.Dispose();
            throw;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(preambleBuf);
        }

        _activeFile = file;
        _activeWriteOffset = preambleBytes;
        _activeMaxLsn = lsn;
        _segments.Add(new SegmentRecord(fileName, lsn, lsn));
    }

    private static void WriteFrame(
        Span<byte> frame,
        LogSequenceNumber lsn,
        long timestampUnixMs,
        ReadOnlySpan<ChangeLog.ChangeRecord> records,
        int walOpCount,
        int payloadLen)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(frame[..8], lsn.Value);
        BinaryPrimitives.WriteInt64LittleEndian(frame.Slice(8, 8), timestampUnixMs);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(16, 4), (uint)walOpCount);
        BinaryPrimitives.WriteInt32LittleEndian(frame.Slice(20, 4), payloadLen);
        frame.Slice(24, 4).Clear();

        if (payloadLen > 0)
        {
            Span<byte> payloadSlice = frame.Slice(CommitHeaderSize, payloadLen);
            DataWriter payloadWriter = new(payloadSlice);
            for (int i = 0; i < records.Length; i++)
            {
                ChangeLog.ChangeRecord rec = records[i];
                if (rec.Action == ChangeAction.None || rec.Table.Schema.IsEphemeral)
                {
                    continue;
                }

                int headerOffset = payloadWriter.WrittenCount;
                payloadWriter.Expand(ChangeBatchFormat.EntryHeaderSize);
                payloadWriter.Advance(ChangeBatchFormat.EntryHeaderSize);
                int rowStart = payloadWriter.WrittenCount;
                rec.Table.WriteCommittedRow(
                    ref payloadWriter,
                    rec.Address,
                    rec.Action == ChangeAction.Delete ? rec.SavedRowIndex : -1);
                int rowBytes = payloadWriter.WrittenCount - rowStart;
                ChangeBatchFormat.WriteEntryHeaderAt(
                    payloadSlice.Slice(headerOffset, ChangeBatchFormat.EntryHeaderSize),
                    rec.Table.Schema.Id,
                    rec.Action,
                    rowBytes);
            }
        }

        uint hash = XxHash32.Compute(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(24, 4), hash);
    }

    private List<SegmentRecord> DiscoverSegments()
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
}
