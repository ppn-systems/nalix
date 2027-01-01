// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Security;
using Nalix.Database.Internal.Tables;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    public void ReplayFrom(
        LogSequenceNumber afterLsn,
        LogSequenceNumber newestSnapshotLsn,
        Action<LogSequenceNumber> onCommitLsn,
        WalOperationCallback onOperation,
        WalOperationCallback? onPrepareBatchOperation = null,
        WalOperationCallback? onCommitBatchOperation = null,
        WalOperationCallback? onSalvagedOperation = null,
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

        // Trailing segments that never held a commit (a torn or zeroed preamble, or a preamble with nothing after it)
        // are set aside first, so the segment before them is recovered as the last one.
        List<(SegmentRecord Segment, ulong AnchorLsn)> emptyTail = [];
        IStorageFile? lastSegmentFile = null;
        bool leftOutUnreadable = false;

        // The highest commit that is known to have been on the disk. An end of the log that stops before it is damaged, not torn.
        ulong requiredTailLsn = newestSnapshotLsn.Value;

        // Every commit up to this LSN is in the recovered state: from the snapshot or from the frames replayed so far.
        ulong recoveredLsn = afterLsn.Value;
        int s = 0;
        long cursor = 0L;
        try
        {
            leftOutUnreadable = this.SetAsideEmptyTailSegments(
                discovered,
                emptyTail,
                rescue,
                out lastSegmentFile,
                out SegmentPreamble lastSegmentPreamble);
            for (int i = 0; i < emptyTail.Count; i++)
            {
                requiredTailLsn = Math.Max(requiredTailLsn, emptyTail[i].AnchorLsn);
            }

            Dictionary<TableId, WalTableSchemaEntry>? lastSegmentSchemas = null;
            int lastSegmentSchemaVersion = 0;
            bool keptDamagedTail = false;

            for (s = this.SkipCoveredSegments(discovered, afterLsn, rescue); s < discovered.Count; s++)
            {
                bool isLastSegment = s == discovered.Count - 1;
                SegmentRecord seg = discovered[s];
                SegmentPreamble preamble = lastSegmentPreamble;
                cursor = 0L;
                using IStorageFile? file = isLastSegment ? lastSegmentFile : this.OpenSegment(seg, out preamble);

                long fileLength = file?.Length ?? 0L;
                string? problem = preamble.Detail;
                if (preamble.State == PreambleState.Valid)
                {
                    problem = null;
                    cursor = preamble.End;
                    if (preamble.PrevMaxLsn > recoveredLsn)
                    {
                        throw MissingCommits(recoveredLsn, preamble.PrevMaxLsn, seg.FileName);
                    }

                    if (rescue is null)
                    {
                        cursor = this.LoadIndex(file!, seg, cursor, fileLength, afterLsn);
                    }
                }

                ulong prevFrameLsn = preamble.PrevMaxLsn;
                while (problem is not null || cursor < fileLength)
                {
                    if (problem is null &&
                        TryReadFrame(file!, seg.BaseLsn.Value, cursor, fileLength, out CommitFrame frame, out byte[] frameBuf, out problem))
                    {
                        try
                        {
                            problem = null;
                            if (frame.Lsn <= prevFrameLsn || frame.Lsn < seg.BaseLsn.Value)
                            {
                                throw new DatabaseCorruptionException(
                                    $"WAL segment '{seg.FileName}' contains out-of-order LSN {frame.Lsn} (previous {prevFrameLsn}).");
                            }

                            if (frame.PrevLsn <= recoveredLsn)
                            {
                                if (frame.Lsn > recoveredLsn)
                                {
                                    if (preamble.Schemas is null)
                                    {
                                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' {preamble.Detail}.");
                                    }

                                    ReplayFrame(
                                        frameBuf.AsSpan(CommitHeaderSize, frame.PayloadLength),
                                        frame,
                                        seg.FileName,
                                        preamble.Schemas,
                                        onOperation,
                                        onPrepareBatchOperation,
                                        onCommitBatchOperation);
                                    onCommitLsn(new LogSequenceNumber(frame.Lsn));
                                }

                                if (seg.Index.Count == 0 || seg.Index[^1].Lsn < frame.Lsn)
                                {
                                    seg.Index.Append(frame.Lsn, cursor);
                                }

                                prevFrameLsn = frame.Lsn;
                                seg.MaxLsn = seg.Index.MaxLsn;
                                recoveredLsn = Math.Max(recoveredLsn, frame.Lsn);
                                cursor += frame.TotalLength;
                                continue;
                            }

                            problem = $"lacks commit {frame.PrevLsn}, which LSN {frame.Lsn} depends on";
                        }
                        finally
                        {
                            BufferLease.ByteArrayPool.Return(frameBuf);
                        }
                    }

                    long resumeOffset = file is null
                        ? -1L
                        : this.FindReplayContinuation(
                            file, seg, isLastSegment, preamble.State, cursor, fileLength, recoveredLsn, requiredTailLsn, problem!);
                    if (resumeOffset < 0L && !isLastSegment && !this.IsFollowedWithoutLoss(discovered, s, recoveredLsn))
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' {problem}.");
                    }

                    problem = null;
                    if (resumeOffset >= 0L)
                    {
                        cursor = resumeOffset;
                        continue;
                    }

                    if (isLastSegment && rescue is null)
                    {
                        // An index loaded from the .idx file may still list the frames that are dropped.
                        seg.Index.TruncateToCount(seg.Index.CountEntriesBefore(cursor), _device, seg.FileName);
                        seg.MaxLsn = seg.Index.MaxLsn;

                        // Commits that the snapshot covers may be among what is dropped. Then the file stays as it is, so that
                        // an open which has to fall back to an older snapshot still sees that they are missing.
                        keptDamagedTail = seg.Index.Count > 0 ? seg.MaxLsn < afterLsn : seg.BaseLsn <= afterLsn;
                        if (!keptDamagedTail)
                        {
                            file!.SetLength(cursor);
                            file.Flush(flushToDisk: true);
                        }
                    }

                    break;
                }

                if (seg.Index.Count == 0 && !keptDamagedTail)
                {
                    // The segment holds no commit: its first write was torn, or its creation failed.
                    if (rescue is not null)
                    {
                        rescue.NoteCommitlessSegment(seg.FileName);
                    }
                    else if (isLastSegment)
                    {
                        file!.Dispose();
                        this.DeleteSegmentFiles(seg.FileName);
                    }
                    else
                    {
                        _device.DeleteFile(seg.FileName);
                        _device.DeleteFile(WalSegmentIndex.GetIndexFileName(seg.FileName));
                    }

                    continue;
                }

                if (rescue is null)
                {
                    seg.Index.FlushToDevice(_device, seg.FileName, flushToDisk: false);
                }

                recoveredLsn = Math.Max(recoveredLsn, seg.MaxLsn.Value);
                lastSegmentSchemas = preamble.Schemas;
                lastSegmentSchemaVersion = preamble.SchemaVersion;
                _segments.Add(seg);
            }

            // The commits that precede an empty tail segment must reach the LSN it was chained to; otherwise the
            // previous segment lost acknowledged commits and the tail segment must not hide that.
            cursor = 0L;
            for (int i = 0; i < emptyTail.Count; i++)
            {
                if (emptyTail[i].AnchorLsn > recoveredLsn)
                {
                    throw MissingCommits(recoveredLsn, emptyTail[i].AnchorLsn, emptyTail[i].Segment.FileName);
                }
            }

            for (int i = 0; i < emptyTail.Count; i++)
            {
                if (rescue is null)
                {
                    this.DeleteSegmentFiles(emptyTail[i].Segment.FileName);
                }
                else
                {
                    rescue.NoteCommitlessSegment(emptyTail[i].Segment.FileName);
                }
            }

            if (rescue is not null)
            {
                // A rescue open is read-only: never reopen the tail for appending or flush it.
                return;
            }

            if (_segments.Count > 0)
            {
                SegmentRecord last = _segments[^1];
                if (keptDamagedTail)
                {
                    // The next frame must name the commits that are missing here as its predecessors.
                    last.MaxLsn = afterLsn;
                }

                _activeMaxLsn = last.MaxLsn;

                if (!keptDamagedTail && this.MatchesCurrentSchema(lastSegmentSchemas, lastSegmentSchemaVersion))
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

                // What replay just read may exist only in the OS cache of a process that was killed. Flush it before
                // the synced marks below start vouching for it in the commits written after this open.
                this.FlushRecoveredTail(last);
            }

            _lastKnownDurableLsn = recoveredLsn;
            _lastSyncedLsn = recoveredLsn;
        }
        catch (Exception ex) when (rescue is not null && RescueRecorder.IsPassedOver(ex))
        {
            string damagedFile = s < discovered.Count ? discovered[s].FileName : emptyTail[^1].Segment.FileName;
            rescue.RecordWalDamage(
                damagedFile,
                cursor,
                this.MeasureRest(damagedFile, cursor),
                new LogSequenceNumber(recoveredLsn + 1UL),
                ex.Message,
                leftOutUnreadable ? null : this.CountLostCommits(discovered, s, cursor, recoveredLsn, emptyTail.Count > 0 ? requiredTailLsn : 0UL));
            if (rescue.IncludesCommitsBehindDamage && onSalvagedOperation is not null)
            {
                this.SalvageCommits(discovered, s, recoveredLsn, onSalvagedOperation, rescue);
            }
        }
        finally
        {
            lastSegmentFile?.Dispose();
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

        // An unreadable preamble falls back to the base LSN; replay reports the damage itself.
        SegmentRecord first = discovered[0];
        return this.TryReadAnchor(first, out ulong anchorLsn) && anchorLsn < first.BaseLsn.Value
            ? new LogSequenceNumber(anchorLsn + 1UL)
            : first.BaseLsn;
    }

    private static DatabaseCorruptionException MissingCommits(ulong recoveredLsn, ulong anchorLsn, string fileName)
        => new($"Missing WAL segment or snapshot covering LSNs {recoveredLsn + 1UL}..{anchorLsn} before '{fileName}'.");

    /// <summary>
    /// Opens a segment that is not the last one. A file that cannot be decrypted at all gives <see langword="null"/> and an
    /// unusable preamble, so that it is judged by what the segments around it prove.
    /// </summary>
    private IStorageFile? OpenSegment(SegmentRecord seg, out SegmentPreamble preamble)
    {
        IStorageFile? file = null;
        try
        {
            file = this.OpenSegmentForRecovery(seg.FileName, writable: false);
            preamble = this.ReadPreamble(file, seg);
            return file;
        }
        catch (DatabaseEncryptionException ex)
        {
            file?.Dispose();
            preamble = SegmentPreamble.Unusable(PreambleState.Invalid, $"cannot be decrypted ({ex.Message})");
            return null;
        }
        catch
        {
            file?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Loads the <c>.idx</c> file of a segment when it is complete, so that replay can start at the first frame that the
    /// snapshot does not cover.
    /// </summary>
    /// <returns>The offset at which replay starts.</returns>
    private long LoadIndex(IStorageFile file, SegmentRecord seg, long preambleEnd, long fileLength, LogSequenceNumber afterLsn)
    {
        Span<byte> header = stackalloc byte[CommitHeaderSize];
        if (!WalSegmentIndex.TryLoad(_device, seg.FileName, seg.BaseLsn, preambleEnd, fileLength, out WalSegmentIndex? index) ||
            index is null ||
            !IsIndexCompleteForSegment(file, index, preambleEnd, fileLength, header))
        {
            return preambleEnd;
        }

        long start = fileLength;
        int startEntry = index.FindFirstEntryAfter(afterLsn);
        if (startEntry >= 0)
        {
            start = index[startEntry].ByteOffset;
            if (file.ReadAt(start, header) != CommitHeaderSize ||
                !header[..4].SequenceEqual(CommitMagic) ||
                new CommitFrame(header).Lsn != index[startEntry].Lsn)
            {
                return preambleEnd;
            }
        }

        seg.Index = index;
        seg.MaxLsn = index.MaxLsn;
        return start;
    }

    /// <summary>
    /// Decides what a damaged region at <paramref name="cursor"/> means. Nothing is missing when an intact frame behind it
    /// continues the recovered commits. Otherwise the end of the last segment counts as torn by a cut, unless something
    /// proves that commits which were on the disk are missing.
    /// </summary>
    /// <returns>The offset of the frame to continue with, or <c>-1</c> when no usable frame follows.</returns>
    private long FindReplayContinuation(
        IStorageFile file,
        SegmentRecord seg,
        bool isLastSegment,
        PreambleState preambleState,
        long cursor,
        long fileLength,
        ulong recoveredLsn,
        ulong requiredTailLsn,
        string problem)
    {
        FrameScan later = ScanFrames(file, seg.BaseLsn.Value, cursor, fileLength, recoveredLsn);
        if (later.ResumeOffset >= 0L || !isLastSegment)
        {
            return later.ResumeOffset;
        }

        // A re-encrypted file says which commits it held, so its start is not needed when all of them are recovered.
        ulong copiedLsn = (file as CipherAppendLogFile)?.LastLsnWhenCopied ?? 0UL;
        if (preambleState != PreambleState.Valid && cursor == 0L && (copiedLsn == 0UL || copiedLsn > recoveredLsn))
        {
            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' {problem}.");
        }

        requiredTailLsn = Math.Max(requiredTailLsn, copiedLsn);
        if (recoveredLsn < requiredTailLsn)
        {
            throw new DatabaseCorruptionException(
                $"WAL segment '{seg.FileName}' {problem} before commit {requiredTailLsn}, which is known to have been on the disk.");
        }

        if (later.Found && later.MaxSyncedLsn > recoveredLsn)
        {
            throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' {problem} before later synced commits.");
        }

        return -1L;
    }

    /// <summary>
    /// Determines whether the segments after <c>segments[index]</c> prove that the unreadable rest of it, or all of it,
    /// held no commit that is still missing.
    /// </summary>
    private bool IsFollowedWithoutLoss(List<SegmentRecord> segments, int index, ulong recoveredLsn)
    {
        for (int i = index + 1; i < segments.Count; i++)
        {
            if (this.TryReadAnchor(segments[i], out ulong anchorLsn))
            {
                return anchorLsn <= recoveredLsn;
            }
        }

        return false;
    }

    private long? MeasureRest(string fileName, long offset)
    {
        try
        {
            using IStorageFile file = this.OpenSegmentForRecovery(fileName, writable: false);
            return file.Length - offset;
        }
        catch (Exception ex) when (ex is DatabaseException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Counts the commits behind <paramref name="recoveredLsn"/>. Every commit uses exactly one LSN, so the count is exact
    /// when the last commit of the log is known: from an empty segment chained to it, or because the log ends with an
    /// intact frame. Otherwise the number is not known.
    /// </summary>
    private long? CountLostCommits(List<SegmentRecord> segments, int damagedIndex, long offset, ulong recoveredLsn, ulong chainedLsn)
    {
        ulong lastLsn = chainedLsn;
        if (lastLsn <= recoveredLsn)
        {
            try
            {
                SegmentRecord last = segments[^1];
                using IStorageFile file = this.OpenSegmentForRecovery(last.FileName, writable: false);
                FrameScan rest = ScanFrames(
                    file,
                    last.BaseLsn.Value,
                    damagedIndex == segments.Count - 1 ? offset : 0L,
                    file.Length,
                    recoveredLsn: null);
                lastLsn = rest.End == file.Length ? rest.LastLsn : 0UL;
            }
            catch (Exception ex) when (ex is DatabaseException or IOException)
            {
                return null;
            }
        }

        return lastLsn > recoveredLsn ? (long)(lastLsn - recoveredLsn) : null;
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

    private static void ReplayFrame(
        ReadOnlySpan<byte> payload,
        in CommitFrame frame,
        string segmentFileName,
        Dictionary<TableId, WalTableSchemaEntry> segmentSchemas,
        WalOperationCallback onOperation,
        WalOperationCallback? onPrepareBatchOperation,
        WalOperationCallback? onCommitBatchOperation)
    {
        if (frame.OperationCount > 1U && onPrepareBatchOperation is not null && onCommitBatchOperation is not null)
        {
            ReplayPayloadOperations(payload, frame.OperationCount, frame.Lsn, segmentFileName, segmentSchemas, onPrepareBatchOperation);
            ReplayPayloadOperations(payload, frame.OperationCount, frame.Lsn, segmentFileName, segmentSchemas, onCommitBatchOperation);
            return;
        }

        ReplayPayloadOperations(payload, frame.OperationCount, frame.Lsn, segmentFileName, segmentSchemas, onOperation);
    }

    private static void ReplayPayloadOperations(
        ReadOnlySpan<byte> payloadSpan,
        uint opCount,
        ulong lsnVal,
        string segmentFileName,
        Dictionary<TableId, WalTableSchemaEntry> segmentSchemas,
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
            if (!segmentSchemas.TryGetValue(tableId, out WalTableSchemaEntry entry))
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

    private static bool IsIndexCompleteForSegment(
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

        CommitFrame frame = new(frameHdr);
        return frame.Lsn == last.Lsn &&
               frame.PayloadLength >= 0 &&
               frame.PayloadLength <= int.MaxValue - CommitHeaderSize &&
               last.ByteOffset + frame.TotalLength == fileLength;
    }

    /// <summary>
    /// Finds the last commit in <paramref name="file"/> that no missing commit precedes, or zero when it holds none or is not
    /// a log segment. Commits behind a gap do not count: recovery drops them when a cut left the gap.
    /// </summary>
    internal static ulong FindLastLsn(string fileName, IStorageFile file)
    {
        if (!TryParseBaseLsn(fileName, out ulong baseLsn) || baseLsn == 0UL)
        {
            return 0UL;
        }

        ulong lastLsn = baseLsn - 1UL;
        long length = file.Length;
        FrameScan next = ScanFrames(file, baseLsn, 0L, length, lastLsn);
        while (next.ResumeOffset >= 0L)
        {
            lastLsn = next.LastLsn;
            next = ScanFrames(file, baseLsn, next.End, length, lastLsn);
        }

        return lastLsn >= baseLsn ? lastLsn : 0UL;
    }

    private static bool TryParseBaseLsn(string name, out ulong baseLsn)
    {
        baseLsn = 0UL;
        return name.Length == 28 &&
            name.StartsWith("wal_", StringComparison.Ordinal) &&
            name.EndsWith(".seg", StringComparison.Ordinal) &&
            ulong.TryParse(name.AsSpan(4, 20), NumberStyles.None, CultureInfo.InvariantCulture, out baseLsn);
    }

    private List<SegmentRecord> DiscoverSegments()
    {
        IReadOnlyList<string> files = _device.ListFiles();
        List<SegmentRecord> result = [];

        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (TryParseBaseLsn(name, out ulong baseLsn))
            {
                result.Add(new SegmentRecord(name, new LogSequenceNumber(baseLsn), new LogSequenceNumber(baseLsn)));
            }
        }

        result.Sort(static (a, b) => a.BaseLsn.CompareTo(b.BaseLsn));
        return result;
    }
}
