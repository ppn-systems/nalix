// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Security;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    /// <summary>
    /// One pass over the log: replays the intact commits in order and decides what every damaged region means.
    /// </summary>
    private sealed class Replayer(
        WriteAheadLog log,
        List<SegmentRecord> segments,
        LogSequenceNumber afterLsn,
        LogSequenceNumber newestSnapshotLsn,
        IWalReplayTarget target,
        RescueRecorder? rescue)
    {
        /// <summary>The log as the files on the device give it. Trailing segments without a commit move to <see cref="_emptyTail"/>.</summary>
        private readonly List<SegmentRecord> _segments = segments;
        private readonly List<(SegmentRecord Segment, ulong AnchorLsn)> _emptyTail = [];
        private IStorageFile? _lastFile;
        private SegmentPreamble _lastPreamble;

        /// <summary>Whether a rescue open had to leave out a newest segment that it cannot decrypt.</summary>
        private bool _leftOutUnreadable;

        /// <summary>The highest commit that is known to have been on the disk. An end of the log that stops before it is damaged, not torn.</summary>
        private ulong _requiredTailLsn = newestSnapshotLsn.Value;

        /// <summary>Every commit up to this LSN is in the recovered state: from the snapshot or from the frames replayed so far.</summary>
        private ulong _recoveredLsn = afterLsn.Value;

        private int _index;
        private long _cursor;
        private Dictionary<TableId, WalTableSchemaEntry>? _newestSchemas;
        private int _newestSchemaVersion;

        /// <summary>Whether the last segment ends with damage that must stay visible to the next open.</summary>
        private bool _keptDamagedTail;

        private bool IsLastSegment => _index == _segments.Count - 1;

        public void Run()
        {
            try
            {
                // Trailing segments that never held a commit (a torn or zeroed preamble, or a preamble with nothing after it)
                // are set aside first, so the segment before them is recovered as the last one.
                this.SetAsideEmptyTailSegments();
                for (int i = 0; i < _emptyTail.Count; i++)
                {
                    _requiredTailLsn = Math.Max(_requiredTailLsn, _emptyTail[i].AnchorLsn);
                }

                for (_index = this.SkipCoveredSegments(); _index < _segments.Count; _index++)
                {
                    this.ReplaySegment(_segments[_index]);
                }

                _cursor = 0L;
                this.FinishEmptyTail();
                if (rescue is null)
                {
                    log.ResumeAppending(_recoveredLsn, afterLsn, _keptDamagedTail, _newestSchemas, _newestSchemaVersion);
                }
            }
            catch (Exception ex) when (rescue is not null && RescueRecorder.IsPassedOver(ex))
            {
                this.RecordDamage(rescue, ex);
            }
            finally
            {
                _lastFile?.Dispose();
            }
        }

        private void RecordDamage(RescueRecorder recorder, Exception cause)
        {
            string fileName = _index < _segments.Count ? _segments[_index].FileName : _emptyTail[^1].Segment.FileName;
            recorder.RecordWalDamage(
                fileName,
                _cursor,
                this.MeasureRest(fileName, _cursor),
                new LogSequenceNumber(_recoveredLsn + 1UL),
                cause.Message,
                _leftOutUnreadable ? null : this.CountLostCommits());
            if (recorder.IncludesCommitsBehindDamage)
            {
                this.SalvageCommits(recorder);
            }
        }

        private void ReplaySegment(SegmentRecord segment)
        {
            SegmentPreamble preamble = _lastPreamble;
            _cursor = 0L;
            using IStorageFile? file = this.IsLastSegment ? _lastFile : log.OpenSegment(segment, out preamble);
            if (preamble.State == PreambleState.Valid)
            {
                _cursor = preamble.End;
                if (preamble.PrevMaxLsn > _recoveredLsn)
                {
                    throw MissingCommits(_recoveredLsn, preamble.PrevMaxLsn, segment.FileName);
                }

                if (rescue is null)
                {
                    _cursor = log.LoadIndex(file!, segment, _cursor, file!.Length, afterLsn);
                }
            }

            this.ReplayFrames(segment, file, in preamble);
            if (segment.Index.Count == 0 && !_keptDamagedTail)
            {
                this.DropCommitlessSegment(segment, file);
                return;
            }

            if (rescue is null)
            {
                segment.Index.FlushToDevice(log._device, segment.FileName, flushToDisk: false);
            }

            _recoveredLsn = Math.Max(_recoveredLsn, segment.MaxLsn.Value);
            _newestSchemas = preamble.Schemas;
            _newestSchemaVersion = preamble.SchemaVersion;
            log._segments.Add(segment);
        }

        /// <summary>
        /// Replays the frames from the cursor on, over damage that cost no commit, and leaves the cursor where the usable part ends.
        /// </summary>
        private void ReplayFrames(SegmentRecord segment, IStorageFile? file, in SegmentPreamble preamble)
        {
            long fileLength = file?.Length ?? 0L;
            string? problem = preamble.State == PreambleState.Valid ? null : preamble.Detail;
            ulong previousLsn = preamble.PrevMaxLsn;
            while (problem is not null || _cursor < fileLength)
            {
                problem ??= this.TryReplayNextFrame(segment, file!, in preamble, fileLength, ref previousLsn);
                if (problem is null)
                {
                    continue;
                }

                long resumeOffset = file is null
                    ? -1L
                    : this.FindReplayContinuation(file, segment, preamble.State, fileLength, problem);
                if (resumeOffset < 0L)
                {
                    if (this.IsLastSegment)
                    {
                        this.DropDamagedTail(segment, file!);
                    }
                    else if (!this.IsFollowedWithoutLoss())
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{segment.FileName}' {problem}.");
                    }

                    return;
                }

                _cursor = resumeOffset;
                problem = null;
            }
        }

        /// <returns>What is wrong at the cursor, or <see langword="null"/> when the frame there was replayed.</returns>
        private string? TryReplayNextFrame(
            SegmentRecord segment,
            IStorageFile file,
            in SegmentPreamble preamble,
            long fileLength,
            ref ulong previousLsn)
        {
            if (!TryReadFrame(file, segment.BaseLsn.Value, _cursor, fileLength, out CommitFrame frame, out byte[] buffer, out string? problem))
            {
                return problem;
            }

            try
            {
                if (frame.Lsn <= previousLsn || frame.Lsn < segment.BaseLsn.Value)
                {
                    throw new DatabaseCorruptionException(
                        $"WAL segment '{segment.FileName}' contains out-of-order LSN {frame.Lsn} (previous {previousLsn}).");
                }

                if (frame.PrevLsn > _recoveredLsn)
                {
                    return $"lacks commit {frame.PrevLsn}, which LSN {frame.Lsn} depends on";
                }

                if (frame.Lsn > _recoveredLsn)
                {
                    if (preamble.Schemas is null)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{segment.FileName}' {preamble.Detail}.");
                    }

                    this.ReplayFrame(buffer.AsSpan(CommitHeaderSize, frame.PayloadLength), in frame, segment.FileName, preamble.Schemas);
                    target.CompleteCommit(new LogSequenceNumber(frame.Lsn));
                }

                if (segment.Index.Count == 0 || segment.Index[^1].Lsn < frame.Lsn)
                {
                    segment.Index.Append(frame.Lsn, _cursor);
                }

                previousLsn = frame.Lsn;
                segment.MaxLsn = segment.Index.MaxLsn;
                _recoveredLsn = Math.Max(_recoveredLsn, frame.Lsn);
                _cursor += frame.TotalLength;
                return null;
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(buffer);
            }
        }

        /// <summary>Cuts the last segment at the cursor, behind which nothing is usable.</summary>
        private void DropDamagedTail(SegmentRecord segment, IStorageFile file)
        {
            if (rescue is not null)
            {
                return;
            }

            // An index loaded from the .idx file may still list the frames that are dropped.
            segment.Index.TruncateToCount(segment.Index.CountEntriesBefore(_cursor), log._device, segment.FileName);
            segment.MaxLsn = segment.Index.MaxLsn;

            // Commits that the snapshot covers may be among what is dropped. Then the file stays as it is, so that
            // an open which has to fall back to an older snapshot still sees that they are missing.
            _keptDamagedTail = segment.Index.Count > 0 ? segment.MaxLsn < afterLsn : segment.BaseLsn <= afterLsn;
            if (!_keptDamagedTail)
            {
                file.SetLength(_cursor);
                file.Flush(flushToDisk: true);
            }
        }

        /// <summary>Removes a segment without any commit: its first write was torn, or its creation failed.</summary>
        private void DropCommitlessSegment(SegmentRecord segment, IStorageFile? file)
        {
            if (rescue is not null)
            {
                rescue.NoteCommitlessSegment(segment.FileName);
            }
            else if (this.IsLastSegment)
            {
                file!.Dispose();
                log.DeleteSegmentFiles(segment.FileName);
            }
            else
            {
                log._device.DeleteFile(segment.FileName);
                log._device.DeleteFile(WalSegmentIndex.GetIndexFileName(segment.FileName));
            }
        }

        /// <summary>
        /// Removes the trailing segments without a commit. The commits before one of them must reach the LSN it was chained to;
        /// otherwise the segment before lost acknowledged commits, and that must not be hidden.
        /// </summary>
        private void FinishEmptyTail()
        {
            for (int i = 0; i < _emptyTail.Count; i++)
            {
                if (_emptyTail[i].AnchorLsn > _recoveredLsn)
                {
                    throw MissingCommits(_recoveredLsn, _emptyTail[i].AnchorLsn, _emptyTail[i].Segment.FileName);
                }
            }

            for (int i = 0; i < _emptyTail.Count; i++)
            {
                if (rescue is null)
                {
                    log.DeleteSegmentFiles(_emptyTail[i].Segment.FileName);
                }
                else
                {
                    rescue.NoteCommitlessSegment(_emptyTail[i].Segment.FileName);
                }
            }
        }

        /// <summary>
        /// Sets aside the leading segments that are kept only as a fallback for an older snapshot, because every commit in
        /// them is in the snapshot that was loaded. They are neither replayed nor verified. The proof is the anchor
        /// of any later segment, so damage in some of them does not matter.
        /// </summary>
        /// <returns>The index of the first segment that replay needs.</returns>
        private int SkipCoveredSegments()
        {
            int first = 0;
            while (first < _segments.Count - 1 && _segments[first].BaseLsn <= afterLsn)
            {
                first++;
            }

            ulong anchorLsn = 0UL;
            while (first > 0 && !(log.TryReadAnchor(_segments[first], out anchorLsn) && anchorLsn <= afterLsn.Value))
            {
                first--;
            }

            for (int i = first - 1; i >= 0; i--)
            {
                _segments[i].MaxLsn = new LogSequenceNumber(anchorLsn);
                _segments[i].IsUnverified = true;
                _segments[i].IsSealed = true;
                if (i > 0 && log.TryReadAnchor(_segments[i], out ulong ownAnchorLsn))
                {
                    anchorLsn = ownAnchorLsn;
                }
            }

            for (int i = 0; i < first; i++)
            {
                log._segments.Add(_segments[i]);
                rescue?.NoteCoveredSegment(_segments[i].FileName);
            }

            return first;
        }

        /// <summary>
        /// Moves trailing segments that never held a commit to the empty tail, and keeps the file (writable unless
        /// for a rescue) and preamble of the last segment that does hold commits.
        /// </summary>
        private void SetAsideEmptyTailSegments()
        {
            while (_segments.Count > 0)
            {
                SegmentRecord candidate = _segments[^1];
                IStorageFile? file = null;
                bool keepOpen = false;
                try
                {
                    file = log.OpenSegmentForRecovery(candidate.FileName, writable: rescue is null);
                    SegmentPreamble preamble = log.ReadPreamble(file, candidate);
                    bool commitless;
                    if (preamble.State == PreambleState.Valid)
                    {
                        commitless = file.Length == preamble.End;
                    }
                    else
                    {
                        // Commits are only written behind a preamble that is on the disk. So a cut during the creation leaves
                        // at most the bytes of one preamble, and a longer file without an intact one is damaged.
                        commitless = log.CanBeTornCreation(file, _segments) &&
                            StorageFileIO.IndexOf(file, 0L, file.Length, CommitMagic) < 0L;
                        if (commitless && preamble.State == PreambleState.UnsupportedVersion)
                        {
                            throw new DatabaseCorruptionException($"WAL segment '{candidate.FileName}' {preamble.Detail}.");
                        }
                    }

                    if (!commitless)
                    {
                        _lastFile = file;
                        _lastPreamble = preamble;
                        keepOpen = true;
                        return;
                    }

                    _emptyTail.Add((candidate, preamble.PrevMaxLsn));
                }
                catch (Exception ex) when (rescue is not null && RescueRecorder.IsPassedOver(ex))
                {
                    // Nothing in the file can be judged, so whether it held a commit stays unknown.
                    rescue.RecordWalDamage(candidate.FileName, 0L, null, null, ex.Message, null);
                    _leftOutUnreadable = true;
                }
                finally
                {
                    if (!keepOpen)
                    {
                        file?.Dispose();
                    }
                }

                _segments.RemoveAt(_segments.Count - 1);
            }
        }

        /// <summary>
        /// Decides what a damaged region at the cursor means. Nothing is missing when an intact frame behind it
        /// continues the recovered commits. Otherwise the end of the last segment counts as torn by a cut, unless something
        /// proves that commits which were on the disk are missing.
        /// </summary>
        /// <returns>The offset of the frame to continue with, or <c>-1</c> when no usable frame follows.</returns>
        private long FindReplayContinuation(
            IStorageFile file,
            SegmentRecord seg,
            PreambleState preambleState,
            long fileLength,
            string problem)
        {
            FrameScan later = ScanFrames(file, seg.BaseLsn.Value, _cursor, fileLength, _recoveredLsn);
            if (later.ResumeOffset >= 0L || !this.IsLastSegment)
            {
                return later.ResumeOffset;
            }

            // A re-encrypted file says which commits it held, so its start is not needed when all of them are recovered.
            ulong copiedLsn = (file as CipherAppendLogFile)?.LastLsnWhenCopied ?? 0UL;
            if (preambleState != PreambleState.Valid && _cursor == 0L && (copiedLsn == 0UL || copiedLsn > _recoveredLsn))
            {
                throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' {problem}.");
            }

            ulong requiredTailLsn = Math.Max(_requiredTailLsn, copiedLsn);
            if (_recoveredLsn < requiredTailLsn)
            {
                throw new DatabaseCorruptionException(
                    $"WAL segment '{seg.FileName}' {problem} before commit {requiredTailLsn}, which is known to have been on the disk.");
            }

            if (later.Found && later.MaxSyncedLsn > _recoveredLsn)
            {
                throw new DatabaseCorruptionException($"WAL segment '{seg.FileName}' {problem} before later synced commits.");
            }

            return -1L;
        }

        /// <summary>
        /// Determines whether the segments after the current one prove that the unreadable rest of it, or all of it,
        /// held no commit that is still missing.
        /// </summary>
        private bool IsFollowedWithoutLoss()
        {
            for (int i = _index + 1; i < _segments.Count; i++)
            {
                if (log.TryReadAnchor(_segments[i], out ulong anchorLsn))
                {
                    return anchorLsn <= _recoveredLsn;
                }
            }

            return false;
        }

        private long? MeasureRest(string fileName, long offset)
        {
            try
            {
                using IStorageFile file = log.OpenSegmentForRecovery(fileName, writable: false);
                return file.Length - offset;
            }
            catch (Exception ex) when (ex is DatabaseException or IOException)
            {
                return null;
            }
        }

        /// <summary>
        /// Counts the commits that are missing behind the recovered ones. Every commit uses exactly one LSN, so the count is exact
        /// when the last commit of the log is known: from an empty segment chained to it, or because the log ends with an
        /// intact frame. Otherwise the number is not known.
        /// </summary>
        private long? CountLostCommits()
        {
            ulong lastLsn = _emptyTail.Count > 0 ? _requiredTailLsn : 0UL;
            if (lastLsn <= _recoveredLsn)
            {
                try
                {
                    SegmentRecord last = _segments[^1];
                    using IStorageFile file = log.OpenSegmentForRecovery(last.FileName, writable: false);
                    FrameScan rest = ScanFrames(
                        file,
                        last.BaseLsn.Value,
                        this.IsLastSegment ? _cursor : 0L,
                        file.Length,
                        recoveredLsn: null);
                    lastLsn = rest.End == file.Length ? rest.LastLsn : 0UL;
                }
                catch (Exception ex) when (ex is DatabaseException or IOException)
                {
                    return null;
                }
            }

            return lastLsn > _recoveredLsn ? (long)(lastLsn - _recoveredLsn) : null;
        }

        private void ReplayFrame(ReadOnlySpan<byte> payload, in CommitFrame frame, string fileName, Dictionary<TableId, WalTableSchemaEntry> schemas)
        {
            if (frame.OperationCount > 1U)
            {
                this.ReplayOperations(payload, in frame, fileName, schemas, WalReplayStep.Prepare);
                this.ReplayOperations(payload, in frame, fileName, schemas, WalReplayStep.Commit);
                return;
            }

            this.ReplayOperations(payload, in frame, fileName, schemas, WalReplayStep.Apply);
        }

        private void ReplayOperations(
            ReadOnlySpan<byte> payload,
            in CommitFrame frame,
            string fileName,
            Dictionary<TableId, WalTableSchemaEntry> schemas,
            WalReplayStep step)
        {
            DataReader reader = new(payload);
            uint decoded = 0U;
            while (ChangeBatchFormat.TryReadEntrySpan(
                ref reader,
                payload,
                out TableId tableId,
                out ChangeAction action,
                out ReadOnlySpan<byte> row))
            {
                if (!schemas.TryGetValue(tableId, out WalTableSchemaEntry entry))
                {
                    throw new DatabaseCorruptionException(
                        $"WAL segment '{fileName}' references unknown table {tableId.Value} at LSN {frame.Lsn}.");
                }

                WalOperation operation = new(tableId, action, row, entry.SchemaHash, entry.Columns);
                target.Replay(in operation, step);
                decoded++;
            }

            if (decoded != frame.OperationCount)
            {
                throw new DatabaseCorruptionException($"WAL commit LSN {frame.Lsn} operation count mismatch.");
            }
        }

        /// <summary>
        /// Applies every intact commit behind a gap of a log that is opened for rescue. The result is not a state the store ever had.
        /// A segment whose schema directory is damaged is passed over, because its rows cannot be decoded safely.
        /// </summary>
        private void SalvageCommits(RescueRecorder recorder)
        {
            for (int i = _index; i < _segments.Count; i++)
            {
                SegmentRecord segment = _segments[i];
                try
                {
                    using IStorageFile file = log.OpenSegmentForRecovery(segment.FileName, writable: false);
                    SegmentPreamble preamble = log.ReadPreamble(file, segment);
                    if (preamble.State != PreambleState.Valid || preamble.Schemas is null)
                    {
                        continue;
                    }

                    long length = file.Length;
                    long cursor = preamble.End;
                    while (cursor >= 0L)
                    {
                        if (!TryReadFrame(file, segment.BaseLsn.Value, cursor, length, out CommitFrame frame, out byte[] buffer, out _))
                        {
                            cursor = StorageFileIO.IndexOf(file, cursor + 1L, length, CommitMagic);
                            continue;
                        }

                        try
                        {
                            if (frame.Lsn > _recoveredLsn)
                            {
                                this.ReplayOperations(
                                    buffer.AsSpan(CommitHeaderSize, frame.PayloadLength),
                                    in frame,
                                    segment.FileName,
                                    preamble.Schemas,
                                    WalReplayStep.Salvage);
                                recorder.NoteSalvagedCommit();
                            }
                        }
                        finally
                        {
                            BufferLease.ByteArrayPool.Return(buffer);
                        }

                        cursor += frame.TotalLength;
                    }
                }
                catch (Exception ex) when (RescueRecorder.IsPassedOver(ex))
                {
                    // The gap that led here is already in the report, and it counts every commit behind it as lost.
                }
            }
        }

        private static DatabaseCorruptionException MissingCommits(ulong recoveredLsn, ulong anchorLsn, string fileName)
            => new($"Missing WAL segment or snapshot covering LSNs {recoveredLsn + 1UL}..{anchorLsn} before '{fileName}'.");
    }
}
