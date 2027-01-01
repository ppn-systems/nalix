// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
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
internal sealed partial class WriteAheadLog : IDisposable
{
    private const int SegmentHeaderSize = 16;
    private const int SchemaFrameHeaderSize = 12;
    private const int CommitHeaderSize = 40;
    private const byte LogVersion = 1;
    private const byte ChecksumAlgXxHash32 = 1;

    private static ReadOnlySpan<byte> SegmentMagic => "NLXWAL"u8;
    private static ReadOnlySpan<byte> CommitMagic => "NLXC"u8;

    private readonly IStorageDevice _device;
    private readonly long _maxSegmentBytes;
    private readonly WalSyncMode _syncMode;
    private readonly IReadOnlyList<ITableStorage> _orderedTables;
    private readonly int _schemaVersion;
    private readonly List<SegmentRecord> _segments = [];
    private byte[] _writeBuffer;
    private int _bufferedCount;

    [SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "Dispose closes it; the analyzer loses track of the field through the rollback retried there.")]
    private IStorageFile? _activeFile;

    private long _activeWriteOffset;
    private LogSequenceNumber _activeMaxLsn;
    private ulong _lastSyncedLsn;
    private ulong _lastKnownDurableLsn;

    /// <summary>
    /// A rollback the device refused. What it had to remove is still in the files and would be replayed at the next open, so nothing
    /// else uses the log before this rollback has succeeded.
    /// </summary>
    private WalSavepoint? _pendingRollback;
    private bool _readOnly;
    private bool _disposed;

    private sealed class SegmentRecord(string fileName, LogSequenceNumber baseLsn, LogSequenceNumber maxLsn)
    {
        public readonly string FileName = fileName;
        public readonly LogSequenceNumber BaseLsn = baseLsn;
        public LogSequenceNumber MaxLsn = maxLsn;
        public WalSegmentIndex Index = new(baseLsn);
        public bool IsSealed;
        public bool IsUnverified;
    }

    public int BufferedBytes => Volatile.Read(ref _bufferedCount);

    public LogSequenceNumber EarliestSegmentBaseLsn
        => _segments.Count > 0 ? _segments[0].BaseLsn : LogSequenceNumber.Zero;

    public WriteAheadLog(
        IStorageDevice device,
        long maxSegmentBytes,
        int writeBufferBytes,
        WalSyncMode syncMode,
        IReadOnlyList<ITableStorage> orderedTables,
        int schemaVersion)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(orderedTables);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegmentBytes, 4096L);
        ArgumentOutOfRangeException.ThrowIfLessThan(writeBufferBytes, 4096);
        ArgumentOutOfRangeException.ThrowIfNegative(schemaVersion);

        _device = device;
        _maxSegmentBytes = maxSegmentBytes;
        _syncMode = syncMode;
        _orderedTables = orderedTables;
        _schemaVersion = schemaVersion;
        _writeBuffer = syncMode == WalSyncMode.Disabled
            ? []
            : BufferLease.ByteArrayPool.Rent(writeBufferBytes);
    }

    public WalSavepoint CaptureSavepoint()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        this.CompletePendingRollback();

        if (Volatile.Read(ref _bufferedCount) > 0)
        {
            this.FlushBufferInternal(flushToDisk: false);
        }

        return new WalSavepoint(
            _segments.Count,
            _activeWriteOffset,
            0,
            _activeMaxLsn,
            _segments.Count > 0 ? _segments[^1].Index.Count : 0,
            _activeFile is not null);
    }

    public void RollbackToSavepoint(WalSavepoint savepoint)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _pendingRollback = savepoint;
        try
        {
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

            if (_segments.Count > 0 && savepoint.ActiveFileWasOpen)
            {
                SegmentRecord last = _segments[^1];
                _activeFile ??= _device.OpenFile(last.FileName, writable: true);
                _activeFile.SetLength(savepoint.ActiveWriteOffset);
                last.MaxLsn = savepoint.ActiveMaxLsn;
                last.Index.TruncateToCount(savepoint.ActiveIndexEntryCount, _device, last.FileName);
            }
            else
            {
                _activeFile?.Dispose();
                _activeFile = null;
            }

            _pendingRollback = null;
        }
        finally
        {
            _activeWriteOffset = savepoint.ActiveWriteOffset;
            Volatile.Write(ref _bufferedCount, savepoint.BufferedCount);
            _activeMaxLsn = savepoint.ActiveMaxLsn;
        }
    }

    private void CompletePendingRollback()
    {
        if (_pendingRollback is WalSavepoint savepoint)
        {
            this.RollbackToSavepoint(savepoint);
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
            int buffered = Volatile.Read(ref _bufferedCount);
            if (buffered > 0 && buffered + totalFrameBytes > _writeBuffer.Length)
            {
                this.FlushBufferInternal(flushToDisk: false);
            }

            this.EnsureActiveSegment(lsn, totalFrameBytes);

            if (totalFrameBytes <= _writeBuffer.Length)
            {
                buffered = Volatile.Read(ref _bufferedCount);
                long frameOffset = _activeWriteOffset + buffered;
                Span<byte> target = _writeBuffer.AsSpan(buffered, totalFrameBytes);
                WriteFrame(target, lsn, timestampUnixMs, _lastSyncedLsn, records, walOpCount, payloadLen);
                Volatile.Write(ref _bufferedCount, buffered + totalFrameBytes);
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
            WriteFrame(frame, lsn, timestampUnixMs, _lastSyncedLsn, records, walOpCount, payloadLen);
            _activeFile!.WriteAt(_activeWriteOffset, frame);
            if (_syncMode == WalSyncMode.FlushPerCommit && !deferDiskFlush)
            {
                _activeFile.Flush(flushToDisk: true);
                if (lsn.Value > _lastSyncedLsn)
                {
                    _lastSyncedLsn = lsn.Value;
                }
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

        this.CompletePendingRollback();
        this.FlushBufferInternal(flushToDisk);
    }

    internal void SuspendActiveFile()
    {
        if (_disposed || _syncMode == WalSyncMode.Disabled)
        {
            return;
        }

        this.Flush(flushToDisk: true);
        _activeFile?.Dispose();
        _activeFile = null;
    }

    internal void ResumeActiveFile()
    {
        if (_disposed ||
            _syncMode == WalSyncMode.Disabled ||
            _activeFile is not null ||
            _segments.Count == 0 ||
            _segments[^1].IsSealed)
        {
            return;
        }

        _activeFile = _device.OpenFile(_segments[^1].FileName, writable: true);
    }

    public void SealActiveSegmentIfAtOrBefore(LogSequenceNumber snapshotLsn)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_segments.Count > 0 &&
            _segments[^1].MaxLsn <= snapshotLsn &&
            Volatile.Read(ref _bufferedCount) == 0)
        {
            _activeFile?.Dispose();
            _activeFile = null;
            _activeWriteOffset = 0L;
            _segments[^1].IsSealed = true;
        }
    }

    public int PruneSegmentsBefore(LogSequenceNumber snapshotLsn)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int removed = 0;
        for (int i = _segments.Count - 1; i >= 0; i--)
        {
            SegmentRecord seg = _segments[i];
            if (seg.MaxLsn <= snapshotLsn)
            {
                if (i == _segments.Count - 1)
                {
                    if (Volatile.Read(ref _bufferedCount) != 0)
                    {
                        continue;
                    }

                    _activeFile?.Dispose();
                    _activeFile = null;
                    _activeWriteOffset = 0L;
                }

                if (seg.MaxLsn.Value > _lastKnownDurableLsn)
                {
                    _lastKnownDurableLsn = seg.MaxLsn.Value;
                }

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
            this.CompletePendingRollback();
            this.FlushBufferInternal(flushToDisk: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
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
        if (_readOnly)
        {
            // A rescue replay never opens an active file; the in-memory indexes it built must not be persisted.
            return;
        }

        int buffered = Volatile.Read(ref _bufferedCount);
        if (buffered > 0 && _activeFile is not null)
        {
            _activeFile.WriteAt(_activeWriteOffset, _writeBuffer.AsSpan(0, buffered));
            _activeWriteOffset += buffered;
            Volatile.Write(ref _bufferedCount, 0);
        }

        if (flushToDisk && _activeFile is not null)
        {
            _activeFile.Flush(flushToDisk: true);
            if (_activeMaxLsn.Value > _lastSyncedLsn)
            {
                _lastSyncedLsn = _activeMaxLsn.Value;
            }
        }

        if (_segments.Count > 0)
        {
            _segments[^1].Index.FlushToDevice(_device, _segments[^1].FileName, flushToDisk);
        }
    }

    private void EnsureActiveSegment(LogSequenceNumber lsn, int nextFrameBytes)
    {
        int buffered = Volatile.Read(ref _bufferedCount);
        if (_activeFile is not null &&
            (_segments.Count == 0 || !_segments[^1].IsSealed) &&
            ((_segments.Count > 0 && _segments[^1].Index.Count == 0 && buffered == 0) ||
             _activeWriteOffset + buffered + nextFrameBytes <= _maxSegmentBytes))
        {
            return;
        }

        this.FlushBufferInternal(flushToDisk: true);
        _activeFile?.Dispose();
        _activeFile = null;

        // Continuity anchor: the highest LSN actually framed in the previous segment (commits that touched
        // only ephemeral tables consume an LSN without a WAL frame, so snapshot LSNs are not used here).
        ulong prevMaxLsn = _segments.Count > 0
            ? _segments[^1].MaxLsn.Value
            : _lastKnownDurableLsn;

        string fileName = string.Format(CultureInfo.InvariantCulture, "wal_{0:D20}.seg", lsn.Value);
        byte[] schemaPayload = WalSchemaDirectoryCodec.BuildPayload(_orderedTables, _schemaVersion, prevMaxLsn);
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

            // The new segment is not tracked in _segments, so a savepoint rollback would not remove it.
            // Left on disk, its partial preamble would later sit between valid segments and fail recovery.
            try
            {
                _device.DeleteFile(fileName);
                _device.DeleteFile(WalSegmentIndex.GetIndexFileName(fileName));
            }
            catch (IOException)
            {
                // Best effort; keep the original failure.
            }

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
        ulong syncedLsn,
        ReadOnlySpan<ChangeLog.ChangeRecord> records,
        int walOpCount,
        int payloadLen)
    {
        CommitMagic.CopyTo(frame[..4]);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.Slice(4, 8), lsn.Value);
        BinaryPrimitives.WriteInt64LittleEndian(frame.Slice(12, 8), timestampUnixMs);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.Slice(20, 8), syncedLsn);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(28, 4), (uint)walOpCount);
        BinaryPrimitives.WriteInt32LittleEndian(frame.Slice(32, 4), payloadLen);
        frame.Slice(36, 4).Clear();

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
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(36, 4), hash);
    }

    public int StreamCommitsFrom(LogSequenceNumber afterLsn, WalCommitReplayCallback callback)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(callback);

        if (_syncMode == WalSyncMode.Disabled || _segments.Count == 0)
        {
            return 0;
        }

        this.Flush(flushToDisk: false);

        int replayed = 0;
        Span<byte> hdr = stackalloc byte[CommitHeaderSize];
        for (int s = 0; s < _segments.Count; s++)
        {
            SegmentRecord seg = _segments[s];
            if (seg.MaxLsn <= afterLsn)
            {
                continue;
            }

            if (seg.IsUnverified)
            {
                throw new InvalidOperationException(
                    $"WAL segment '{seg.FileName}' is covered by a snapshot and was not loaded; commits up to LSN {seg.MaxLsn.Value} can no longer be streamed.");
            }

            if (seg.Index.Count == 0)
            {
                continue;
            }

            int startIdx = seg.Index.FindFirstEntryAfter(afterLsn);
            if (startIdx < 0)
            {
                continue;
            }

            using IStorageFile file = _device.OpenFile(seg.FileName, writable: false);
            long fileLength = file.Length;
            for (int e = startIdx; e < seg.Index.Count; e++)
            {
                WalIndexEntry entry = seg.Index[e];
                if (file.ReadAt(entry.ByteOffset, hdr) != CommitHeaderSize ||
                    !hdr[..4].SequenceEqual(CommitMagic))
                {
                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading indexed commit header.");
                }

                ulong lsnVal = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(4, 8));
                if (lsnVal != entry.Lsn)
                {
                    throw new DatabaseCorruptionException(
                        $"WAL segment '{seg.FileName}' indexed LSN mismatch (expected {entry.Lsn}, found {lsnVal}).");
                }

                long tsUnixMs = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(12, 8));
                int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(32, 4));
                uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(36, 4));
                if (payloadLen < 0 ||
                    payloadLen > int.MaxValue - CommitHeaderSize ||
                    entry.ByteOffset < 0L ||
                    entry.ByteOffset + CommitHeaderSize + payloadLen > fileLength)
                {
                    throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has invalid indexed commit payload length.");
                }

                int totalBytes = CommitHeaderSize + payloadLen;
                byte[] frameBuf = BufferLease.ByteArrayPool.Rent(totalBytes);
                try
                {
                    if (file.ReadAt(entry.ByteOffset, frameBuf.AsSpan(0, totalBytes)) != totalBytes)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading indexed commit payload.");
                    }

                    frameBuf.AsSpan(36, 4).Clear();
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

}
