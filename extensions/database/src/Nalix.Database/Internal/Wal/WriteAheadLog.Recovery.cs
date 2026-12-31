// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Options;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    public void ReplayFrom(
        LogSequenceNumber afterLsn,
        Action<LogSequenceNumber> onCommitLsn,
        WalOperationCallback onOperation,
        WalOperationCallback? onPrepareBatchOperation = null,
        WalOperationCallback? onCommitBatchOperation = null,
        RescueRecorder? rescue = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(onCommitLsn);
        ArgumentNullException.ThrowIfNull(onOperation);

        _readOnly = rescue is not null;
        _segments.Clear();
        _activeFile?.Dispose();
        _activeFile = null;
        _activeWriteOffset = 0L;
        _activeMaxLsn = afterLsn;
        _lastSyncedLsn = afterLsn.Value;
        _lastKnownDurableLsn = afterLsn.Value;
        Volatile.Write(ref _bufferedCount, 0);

        List<SegmentRecord> discovered = this.DiscoverSegments();
        if (discovered.Count == 0)
        {
            return;
        }

        Span<byte> segHeader = stackalloc byte[SegmentHeaderSize];
        Span<byte> schemaFrameHdr = stackalloc byte[SchemaFrameHeaderSize];
        Span<byte> frameHdr = stackalloc byte[CommitHeaderSize];
        ulong expectedContinuityLsn = afterLsn.Value;
        Dictionary<TableId, WalTableSchemaEntry>? lastSegmentSchemas = null;
        int lastSegmentSchemaVersion = 0;

        for (int s = 0; s < discovered.Count; s++)
        {
            bool isLastSegment = s == discovered.Count - 1;
            SegmentRecord seg = discovered[s];
            Dictionary<TableId, WalTableSchemaEntry>? segmentSchemas = null;
            int segmentSchemaVersion = 0;
            ulong segmentPrevMaxLsn = 0UL;
            long fileLength;
            bool deleteEmptyTornSegment = false;

            try
            {
                using IStorageFile file = _device.OpenFile(seg.FileName, writable: isLastSegment && rescue is null);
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
                        if (isLastSegment && StorageFileIO.IsAllZero(file))
                        {
                            deleteEmptyTornSegment = true;
                        }
                        else
                        {
                            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' has an invalid segment header.");
                        }
                    }
                    else if (BinaryPrimitives.ReadUInt64LittleEndian(segHeader.Slice(8, 8)) != seg.BaseLsn.Value)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' header base LSN does not match its file name.");
                    }

                    if (!deleteEmptyTornSegment)
                    {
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

                            if (fileLength < SegmentHeaderSize + SchemaFrameHeaderSize + (long)schemaPayloadLen)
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

                                    segmentSchemas = WalSchemaDirectoryCodec.Parse(
                                        schemaBuf.AsSpan(0, schemaPayloadLen),
                                        seg.FileName,
                                        out segmentSchemaVersion,
                                        out segmentPrevMaxLsn);

                                    if (segmentSchemaVersion > _schemaVersion)
                                    {
                                        throw new DatabaseSchemaMismatchException(
                                            $"WAL segment '{seg.FileName}' was written by schema version {segmentSchemaVersion}, which is newer than the current application schema version {_schemaVersion}.");
                                    }
                                }
                                finally
                                {
                                    BufferLease.ByteArrayPool.Return(schemaBuf);
                                }

                                cursor += SchemaFrameHeaderSize + schemaPayloadLen;
                            }
                        }
                    }
                }

                if (!deleteEmptyTornSegment)
                {
                    if (segmentPrevMaxLsn > expectedContinuityLsn)
                    {
                        throw new DatabaseCorruptionException(
                            $"Missing WAL segment or snapshot covering LSNs {expectedContinuityLsn + 1UL}..{segmentPrevMaxLsn} before '{seg.FileName}'.");
                    }

                    if (rescue is null &&
                        WalSegmentIndex.TryLoad(_device, seg.FileName, seg.BaseLsn, cursor, fileLength, out WalSegmentIndex? loadedIdx) &&
                        loadedIdx is not null &&
                        this.IsIndexCompleteForSegment(file, loadedIdx, cursor, fileLength, frameHdr))
                    {
                        int startEntry = loadedIdx.FindFirstEntryAfter(afterLsn);
                        bool useLoadedIndex = true;
                        long nextCursor;

                        if (startEntry > 0)
                        {
                            long entryOffset = loadedIdx[startEntry].ByteOffset;
                            if (file.ReadAt(entryOffset, frameHdr) != CommitHeaderSize ||
                                !frameHdr[..4].SequenceEqual(CommitMagic) ||
                                BinaryPrimitives.ReadUInt64LittleEndian(frameHdr.Slice(4, 8)) != loadedIdx[startEntry].Lsn)
                            {
                                useLoadedIndex = false;
                                nextCursor = cursor;
                            }
                            else
                            {
                                nextCursor = entryOffset;
                            }
                        }
                        else if (startEntry == 0)
                        {
                            nextCursor = afterLsn == LogSequenceNumber.Zero ? cursor : loadedIdx[0].ByteOffset;
                        }
                        else
                        {
                            nextCursor = fileLength;
                        }

                        if (useLoadedIndex)
                        {
                            seg.Index = loadedIdx;
                            seg.MaxLsn = loadedIdx.MaxLsn;
                            cursor = nextCursor;
                        }
                        else
                        {
                            seg.Index = new WalSegmentIndex(seg.BaseLsn);
                        }
                    }
                    else
                    {
                        seg.Index = new WalSegmentIndex(seg.BaseLsn);
                    }

                    ulong lastGoodLsn = expectedContinuityLsn;
                    ulong prevFrameLsn = segmentPrevMaxLsn;
                    long scannedFileLength = fileLength;

                    while (cursor < fileLength)
                    {
                        long remaining = fileLength - cursor;
                        if (remaining < CommitHeaderSize)
                        {
                            this.HandleCorruptOrTornPlainFrame(
                                file,
                                seg.FileName,
                                isLastSegment,
                                cursor,
                                lastGoodLsn,
                                ref fileLength,
                                "contains a truncated commit header",
                                rescue);
                            break;
                        }

                        int readHdr = file.ReadAt(cursor, frameHdr);
                        if (readHdr != CommitHeaderSize)
                        {
                            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' failed reading commit header.");
                        }

                        if (!frameHdr[..4].SequenceEqual(CommitMagic))
                        {
                            this.HandleCorruptOrTornPlainFrame(
                                file,
                                seg.FileName,
                                isLastSegment,
                                cursor,
                                lastGoodLsn,
                                ref fileLength,
                                "has an invalid commit frame magic",
                                rescue);
                            break;
                        }

                        ulong lsnVal = BinaryPrimitives.ReadUInt64LittleEndian(frameHdr.Slice(4, 8));
                        uint opCount = BinaryPrimitives.ReadUInt32LittleEndian(frameHdr.Slice(28, 4));
                        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(frameHdr.Slice(32, 4));
                        uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(frameHdr.Slice(36, 4));

                        if (payloadLen < 0 ||
                            payloadLen > int.MaxValue - CommitHeaderSize ||
                            cursor + CommitHeaderSize + payloadLen > fileLength)
                        {
                            this.HandleCorruptOrTornPlainFrame(
                                file,
                                seg.FileName,
                                isLastSegment,
                                cursor,
                                lastGoodLsn,
                                ref fileLength,
                                "contains a truncated commit payload",
                                rescue);
                            break;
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

                            frameBuf.AsSpan(36, 4).Clear();
                            uint actualHash = XxHash32.Compute(frameBuf.AsSpan(0, totalFrameBytes));
                            if (actualHash != expectedHash)
                            {
                                this.HandleCorruptOrTornPlainFrame(
                                    file,
                                    seg.FileName,
                                    isLastSegment,
                                    cursor,
                                    lastGoodLsn,
                                    ref fileLength,
                                    $"checksum mismatch at LSN {lsnVal}",
                                    rescue);
                                break;
                            }

                            if (lsnVal <= prevFrameLsn || lsnVal < seg.BaseLsn.Value)
                            {
                                throw new DatabaseCorruptionException(
                                    $"WAL segment '{seg.FileName}' contains out-of-order LSN {lsnVal} (previous {prevFrameLsn}).");
                            }

                            prevFrameLsn = lsnVal;
                            LogSequenceNumber commitLsn = new(lsnVal);
                            if (commitLsn > seg.MaxLsn)
                            {
                                seg.MaxLsn = commitLsn;
                            }

                            if (seg.Index.Count == 0 || seg.Index[^1].Lsn < lsnVal)
                            {
                                seg.Index.Append(lsnVal, cursor);
                            }

                            if (lsnVal > lastGoodLsn)
                            {
                                lastGoodLsn = lsnVal;
                            }

                            if (commitLsn > afterLsn)
                            {
                                ReadOnlySpan<byte> payloadSpan = frameBuf.AsSpan(CommitHeaderSize, payloadLen);
                                if (opCount > 1U &&
                                    onPrepareBatchOperation is not null &&
                                    onCommitBatchOperation is not null)
                                {
                                    ReplayPayloadOperations(
                                        payloadSpan,
                                        opCount,
                                        lsnVal,
                                        seg.FileName,
                                        segmentSchemas,
                                        onPrepareBatchOperation);
                                    ReplayPayloadOperations(
                                        payloadSpan,
                                        opCount,
                                        lsnVal,
                                        seg.FileName,
                                        segmentSchemas,
                                        onCommitBatchOperation);
                                }
                                else
                                {
                                    ReplayPayloadOperations(
                                        payloadSpan,
                                        opCount,
                                        lsnVal,
                                        seg.FileName,
                                        segmentSchemas,
                                        onOperation);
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

                    if (rescue is null && fileLength < scannedFileLength)
                    {
                        // A torn tail was cut off; an index loaded from the .idx file may still list the
                        // frames that were dropped, so trim it back to the surviving frames.
                        seg.Index.TruncateToCount(seg.Index.CountEntriesBefore(fileLength), _device, seg.FileName);
                        seg.MaxLsn = seg.Index.MaxLsn;
                    }

                    if (isLastSegment && seg.Index.Count == 0)
                    {
                        deleteEmptyTornSegment = true;
                    }
                }
            }
            catch (Exception ex) when (rescue is not null && RescueRecorder.IsDamage(ex))
            {
                rescue.RecordWalDamage(
                    seg.FileName,
                    0L,
                    null,
                    new LogSequenceNumber(expectedContinuityLsn + 1UL),
                    ex.Message,
                    0);
            }

            if (rescue is not null &&
                (rescue.WalReplayStopped || rescue.IsWalSegmentDamaged(seg.FileName)))
            {
                rescue.StopWalReplay();
                for (int later = s + 1; later < discovered.Count; later++)
                {
                    rescue.AddLostCommits(this.CountIntactCommits(discovered[later].FileName));
                }

                break;
            }

            if (deleteEmptyTornSegment)
            {
                if (rescue is null)
                {
                    _device.DeleteFile(seg.FileName);
                    _device.DeleteFile(WalSegmentIndex.GetIndexFileName(seg.FileName));
                }

                continue;
            }

            if (rescue is null && seg.Index.Count > 0)
            {
                seg.Index.FlushToDevice(_device, seg.FileName, flushToDisk: false);
            }

            if (seg.MaxLsn.Value > expectedContinuityLsn)
            {
                expectedContinuityLsn = seg.MaxLsn.Value;
            }

            lastSegmentSchemas = segmentSchemas;
            lastSegmentSchemaVersion = segmentSchemaVersion;
            _segments.Add(seg);
        }

        _lastKnownDurableLsn = Math.Max(afterLsn.Value, expectedContinuityLsn);
        _lastSyncedLsn = _lastKnownDurableLsn;

        if (rescue is not null)
        {
            // A rescue open is read-only: never reopen the last segment for appending.
            return;
        }

        if (_segments.Count > 0)
        {
            SegmentRecord last = _segments[^1];
            _activeMaxLsn = last.MaxLsn > afterLsn ? last.MaxLsn : afterLsn;

            if (this.MatchesCurrentSchema(lastSegmentSchemas, lastSegmentSchemaVersion))
            {
                _activeFile = _device.OpenFile(last.FileName, writable: true);
                _activeWriteOffset = _activeFile.Length;
            }
            else
            {
                last.IsSealed = true;
                _activeFile = null;
                _activeWriteOffset = 0L;
            }
        }
    }

    public LogSequenceNumber GetReplayCoverageStartLsn()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        List<SegmentRecord> discovered = this.DiscoverSegments();
        if (discovered.Count == 0)
        {
            return LogSequenceNumber.Zero;
        }

        SegmentRecord first = discovered[0];
        try
        {
            if (this.TryReadSegmentPrevMaxLsn(first, out ulong prevMaxLsn) && prevMaxLsn < first.BaseLsn.Value)
            {
                return new LogSequenceNumber(prevMaxLsn + 1UL);
            }
        }
        catch (Exception ex) when (ex is DatabaseException or IOException)
        {
            // Unreadable preamble: fall back to the base LSN; replay reports the damage itself.
        }

        return first.BaseLsn;
    }

    private bool TryReadSegmentPrevMaxLsn(SegmentRecord seg, out ulong prevMaxLsn)
    {
        prevMaxLsn = 0UL;
        using IStorageFile file = _device.OpenFile(seg.FileName, writable: false);

        Span<byte> segHeader = stackalloc byte[SegmentHeaderSize];
        Span<byte> schemaFrameHdr = stackalloc byte[SchemaFrameHeaderSize];
        if (file.ReadAt(0L, segHeader) != SegmentHeaderSize ||
            !segHeader[..6].SequenceEqual(SegmentMagic) ||
            segHeader[6] != LogVersion ||
            segHeader[7] != ChecksumAlgXxHash32 ||
            BinaryPrimitives.ReadUInt64LittleEndian(segHeader.Slice(8, 8)) != seg.BaseLsn.Value ||
            file.ReadAt(SegmentHeaderSize, schemaFrameHdr) != SchemaFrameHeaderSize)
        {
            return false;
        }

        int schemaPayloadLen = BinaryPrimitives.ReadInt32LittleEndian(schemaFrameHdr[..4]);
        uint invLen = BinaryPrimitives.ReadUInt32LittleEndian(schemaFrameHdr.Slice(4, 4));
        uint expectedSchemaHash = BinaryPrimitives.ReadUInt32LittleEndian(schemaFrameHdr.Slice(8, 4));
        if (schemaPayloadLen < 0 ||
            unchecked((uint)schemaPayloadLen) != ~invLen ||
            file.Length < SegmentHeaderSize + SchemaFrameHeaderSize + (long)schemaPayloadLen)
        {
            return false;
        }

        byte[] schemaBuf = BufferLease.ByteArrayPool.Rent(schemaPayloadLen);
        try
        {
            Span<byte> payload = schemaBuf.AsSpan(0, schemaPayloadLen);
            if (file.ReadAt(SegmentHeaderSize + SchemaFrameHeaderSize, payload) != schemaPayloadLen ||
                XxHash32.Compute(payload) != expectedSchemaHash)
            {
                return false;
            }

            _ = WalSchemaDirectoryCodec.Parse(payload, seg.FileName, out _, out prevMaxLsn);
            return true;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(schemaBuf);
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

    private void HandleCorruptOrTornPlainFrame(
        IStorageFile file,
        string fileName,
        bool isLastSegment,
        long cursor,
        ulong lastGoodLsn,
        ref long fileLength,
        string detail,
        RescueRecorder? rescue)
    {
        if (rescue is not null)
        {
            // Read-only rescue: classify exactly like a normal open, but record instead of throwing/truncating.
            _ = ScanForwardForValidPlainFrame(
                file,
                cursor + 1L,
                fileLength,
                out bool laterFrameFound,
                out ulong laterFrameSyncedLsn,
                out int laterFrameCount);
            rescue.StopWalReplay();
            if (!isLastSegment || (laterFrameFound && laterFrameSyncedLsn > lastGoodLsn))
            {
                rescue.RecordWalDamage(
                    fileName,
                    cursor,
                    fileLength - cursor,
                    new LogSequenceNumber(lastGoodLsn + 1UL),
                    $"WAL segment '{fileName}' {detail}.",
                    1 + laterFrameCount);
            }

            return;
        }

        if (!isLastSegment)
        {
            throw new DatabaseCorruptionException($"WAL segment '{fileName}' {detail}.");
        }

        if (ScanForwardForValidPlainFrame(file, cursor + 1L, fileLength, out bool foundLater, out ulong laterSyncedLsn, out _) &&
            foundLater &&
            laterSyncedLsn > lastGoodLsn)
        {
            throw new DatabaseCorruptionException($"WAL segment '{fileName}' {detail} before later synced commits.");
        }

        file.SetLength(cursor);
        file.Flush(flushToDisk: true);
        fileLength = cursor;
    }

    private int CountIntactCommits(string fileName)
    {
        try
        {
            using IStorageFile file = _device.OpenFile(fileName, writable: false);
            _ = ScanForwardForValidPlainFrame(file, SegmentHeaderSize, file.Length, out _, out _, out int count);
            return count;
        }
        catch (Exception ex) when (ex is DatabaseException or IOException)
        {
            return 0;
        }
    }

    private bool MatchesCurrentSchema(
        Dictionary<TableId, WalTableSchemaEntry>? segmentSchemas,
        int segmentSchemaVersion)
    {
        if (segmentSchemas is null || segmentSchemaVersion != _schemaVersion)
        {
            return false;
        }

        int persistentCount = 0;
        for (int i = 0; i < _orderedTables.Count; i++)
        {
            ITableStorage table = _orderedTables[i];
            if (table.Schema.IsEphemeral)
            {
                continue;
            }

            persistentCount++;
            if (!segmentSchemas.TryGetValue(table.Schema.Id, out WalTableSchemaEntry entry) ||
                entry.SchemaHash != table.Schema.SchemaHash)
            {
                return false;
            }
        }

        return persistentCount == segmentSchemas.Count;
    }

    private static void ReplayPayloadOperations(
        ReadOnlySpan<byte> payloadSpan,
        uint opCount,
        ulong lsnVal,
        string segmentFileName,
        Dictionary<TableId, WalTableSchemaEntry>? segmentSchemas,
        WalOperationCallback callback)
    {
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
                    $"WAL segment '{segmentFileName}' references unknown table {tableId.Value} at LSN {lsnVal}.");
            }

            callback(tableId, action, rowBytes, entry.SchemaHash, entry.Columns);
            decoded++;
        }

        if (decoded != opCount)
        {
            throw new DatabaseCorruptionException($"WAL commit LSN {lsnVal} operation count mismatch.");
        }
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

        if (file.ReadAt(last.ByteOffset, frameHdr) != CommitHeaderSize ||
            !frameHdr[..4].SequenceEqual(CommitMagic))
        {
            return false;
        }

        ulong lsnVal = BinaryPrimitives.ReadUInt64LittleEndian(frameHdr.Slice(4, 8));
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(frameHdr.Slice(32, 4));
        return lsnVal == last.Lsn &&
               payloadLen >= 0 &&
               payloadLen <= int.MaxValue - CommitHeaderSize &&
               last.ByteOffset + CommitHeaderSize + payloadLen == fileLength;
    }

    private static bool ScanForwardForValidPlainFrame(
        IStorageFile file,
        long startOffset,
        long fileLength,
        out bool foundLater,
        out ulong laterSyncedLsn,
        out int validFrameCount)
    {
        foundLater = false;
        laterSyncedLsn = 0UL;
        validFrameCount = 0;

        if (fileLength - startOffset < CommitHeaderSize)
        {
            return false;
        }

        const int windowSize = 4096;
        byte[] scanBuf = BufferLease.ByteArrayPool.Rent(windowSize + 3);
        Span<byte> hdr = stackalloc byte[CommitHeaderSize];
        long cursor = startOffset;

        try
        {
            while (cursor <= fileLength - CommitHeaderSize)
            {
                int chunkLen = (int)Math.Min(windowSize, fileLength - cursor);
                int read = file.ReadAt(cursor, scanBuf.AsSpan(0, chunkLen));
                if (read < 4)
                {
                    break;
                }

                int searchPos = 0;
                while (searchPos <= read - 4)
                {
                    int idx = scanBuf.AsSpan(searchPos, read - searchPos).IndexOf(CommitMagic);
                    if (idx < 0)
                    {
                        break;
                    }

                    long candidateOffset = cursor + searchPos + idx;
                    if (candidateOffset + CommitHeaderSize <= fileLength &&
                        file.ReadAt(candidateOffset, hdr) == CommitHeaderSize)
                    {
                        ulong lsnVal = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(4, 8));
                        ulong syncedLsn = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(20, 8));
                        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(32, 4));
                        uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(36, 4));

                        if (lsnVal > 0UL &&
                            payloadLen >= 0 &&
                            payloadLen <= int.MaxValue - CommitHeaderSize &&
                            candidateOffset + CommitHeaderSize + payloadLen <= fileLength)
                        {
                            int totalFrameBytes = CommitHeaderSize + payloadLen;
                            byte[] frameBuf = BufferLease.ByteArrayPool.Rent(totalFrameBytes);
                            try
                            {
                                if (file.ReadAt(candidateOffset, frameBuf.AsSpan(0, totalFrameBytes)) == totalFrameBytes)
                                {
                                    frameBuf.AsSpan(36, 4).Clear();
                                    if (XxHash32.Compute(frameBuf.AsSpan(0, totalFrameBytes)) == expectedHash)
                                    {
                                        // Frames buffered in the same sync window share an older synced LSN, so keep
                                        // scanning: any later frame may prove the damaged region was synced.
                                        foundLater = true;
                                        validFrameCount++;
                                        laterSyncedLsn = Math.Max(laterSyncedLsn, syncedLsn);
                                    }
                                }
                            }
                            finally
                            {
                                BufferLease.ByteArrayPool.Return(frameBuf);
                            }
                        }
                    }

                    searchPos += idx + 1;
                }

                cursor += Math.Max(1, read - 3);
            }

            return foundLater;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(scanBuf);
        }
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
