// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Wal;

internal sealed partial class WriteAheadLog
{
    /// <summary>
    /// Hands every commit behind <paramref name="afterLsn"/> to <paramref name="target"/> and gets the log ready for the next commit.
    /// With <paramref name="rescue"/> the log is only read, and damage is recorded instead of thrown.
    /// </summary>
    /// <param name="afterLsn">The commit up to which the tables are already filled, from the snapshot.</param>
    /// <param name="newestSnapshotLsn">The commit of the newest snapshot, which was not necessarily the one that could be loaded.</param>
    /// <param name="target">Receives the commits.</param>
    /// <param name="rescue">The recorder of a rescue open.</param>
    public void ReplayFrom(
        LogSequenceNumber afterLsn,
        LogSequenceNumber newestSnapshotLsn,
        IWalReplayTarget target,
        RescueRecorder? rescue = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);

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
        if (discovered.Count > 0)
        {
            new Replayer(this, discovered, afterLsn, newestSnapshotLsn, target, rescue).Run();
        }
    }

    /// <summary>
    /// Opens the last segment for the next commit, or seals it when its rest is damaged or its schema is not the current one.
    /// </summary>
    private void ResumeAppending(
        ulong recoveredLsn,
        LogSequenceNumber afterLsn,
        bool keptDamagedTail,
        Dictionary<TableId, WalTableSchemaEntry>? lastSchemas,
        int lastSchemaVersion)
    {
        if (_segments.Count > 0)
        {
            SegmentRecord last = _segments[^1];
            if (keptDamagedTail)
            {
                // The next frame must name the commits that are missing here as its predecessors.
                last.MaxLsn = afterLsn;
            }

            _activeMaxLsn = last.MaxLsn;

            if (!keptDamagedTail && this.MatchesCurrentSchema(lastSchemas, lastSchemaVersion))
            {
                _activeFile = _device.OpenFile(last.FileName, writable: true);
                _activeWriteOffset = _activeFile.Length;
            }
            else
            {
                last.IsSealed = true;
            }

            // What replay just read may exist only in the OS cache of a process that was killed. Flush it before
            // the synced marks below start vouching for it in the commits written after this open.
            this.FlushRecoveredTail(last);
        }

        _lastKnownDurableLsn = recoveredLsn;
        _lastSyncedLsn = recoveredLsn;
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
