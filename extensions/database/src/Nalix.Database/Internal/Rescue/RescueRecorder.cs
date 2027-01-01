// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Rescue;

/// <summary>
/// Collects what a read-only rescue open used and skipped. Its presence switches the recovery code paths
/// (snapshot loading, WAL replay, encrypted log scanning) from "refuse or repair" to "record and keep going".
/// </summary>
internal sealed class RescueRecorder
{
    private readonly List<DatabaseRescueDamage> _snapshotDamages = [];
    private readonly Dictionary<TableId, long> _snapshotExpectedRows = [];
    private readonly Dictionary<TableId, long> _snapshotLoadedRows = [];
    private readonly List<string> _coveredSegments = [];
    private readonly List<string> _commitlessTailSegments = [];
    private DatabaseRescueDamage? _walDamage;
    private string? _snapshotFileName;
    private LogSequenceNumber _snapshotLsn;
    private ulong _firstReplayedLsn;
    private ulong _lastReplayedLsn;
    private long _replayedCommitCount;

    public bool WalReplayStopped { get; private set; }

    public bool HasSnapshotDamages => _snapshotDamages.Count > 0;

    /// <summary>
    /// Determines whether <paramref name="exception"/> describes damaged persisted data (as opposed to a wrong key,
    /// a schema mismatch or an I/O failure) that a rescue open may skip.
    /// </summary>
    public static bool IsDamage(Exception exception)
        => exception is DatabaseCorruptionException ||
           exception is DatabaseEncryptionException
           {
               ErrorCode: DatabaseEncryptionErrorCode.AuthenticationFailed or DatabaseEncryptionErrorCode.CorruptedFileHeader
           };

    public void NoteCoveredSegment(string fileName) => _coveredSegments.Add(fileName);

    public void NoteCommitlessTailSegment(string fileName) => _commitlessTailSegments.Add(fileName);

    public void StopWalReplay() => this.WalReplayStopped = true;

    public bool IsWalSegmentDamaged(string fileName)
        => _walDamage is not null && string.Equals(_walDamage.FileName, fileName, StringComparison.Ordinal);

    public void NoteReplayedCommit(LogSequenceNumber lsn)
    {
        if (_replayedCommitCount++ == 0)
        {
            _firstReplayedLsn = lsn.Value;
        }

        _lastReplayedLsn = lsn.Value;
    }

    public void AddLostCommits(int count)
    {
        if (_walDamage is not null && count > 0)
        {
            _walDamage.LostCommitCount = (_walDamage.LostCommitCount ?? 0L) + count;
        }
    }

    public void RecordWalDamage(
        string fileName,
        long offset,
        long? length,
        LogSequenceNumber firstLostLsn,
        string reason,
        int lostCommits)
    {
        this.WalReplayStopped = true;
        if (_walDamage is not null)
        {
            if (!this.IsWalSegmentDamaged(fileName))
            {
                return;
            }

            // The encrypted layer already reported this segment: keep its position, add the log-level detail.
            _walDamage.Length = length;
            _walDamage.FirstLostLsn = firstLostLsn;
            _walDamage.LostCommitCount = lostCommits;
            _walDamage.Reason = $"{_walDamage.Reason} {reason}";
            return;
        }

        _walDamage = new DatabaseRescueDamage(DatabaseRescueDamageKind.Wal, fileName, offset, reason)
        {
            Length = length,
            FirstLostLsn = firstLostLsn,
            LostCommitCount = lostCommits,
        };
    }

    public void RecordStorageDamage(string fileName, long offset, string reason)
        => _walDamage ??= new DatabaseRescueDamage(DatabaseRescueDamageKind.Wal, fileName, offset, reason);

    public void UseSnapshot(string fileName, LogSequenceNumber lsn)
    {
        _snapshotFileName = fileName;
        _snapshotLsn = lsn;
    }

    public void RecordSnapshotDamage(string fileName, long offset, long? length, string reason)
        => _snapshotDamages.Add(new DatabaseRescueDamage(DatabaseRescueDamageKind.Snapshot, fileName, offset, reason)
        {
            Length = length,
        });

    public void NoteSnapshotTableExpected(TableId id, long expectedRows) => _snapshotExpectedRows[id] = expectedRows;

    public void NoteSnapshotTableLoaded(TableId id, long loadedRows) => _snapshotLoadedRows[id] = loadedRows;

    public void ResetSnapshotProgress()
    {
        _snapshotExpectedRows.Clear();
        _snapshotLoadedRows.Clear();
    }

    public DatabaseRescueReport CreateReport(IReadOnlyList<ITableStorage> tables, LogSequenceNumber recoveredLsn)
    {
        List<DatabaseRescueDamage> damages = [.. _snapshotDamages];
        if (_walDamage is not null)
        {
            _walDamage.FirstLostLsn ??= new LogSequenceNumber(Math.Max(_snapshotLsn.Value, _lastReplayedLsn) + 1UL);
            damages.Add(_walDamage);
        }

        List<DatabaseRescueTableReport> tableReports = new(tables.Count);
        for (int i = 0; i < tables.Count; i++)
        {
            ITableStorage table = tables[i];
            if (table.Schema.IsEphemeral)
            {
                continue;
            }

            long? expected = _snapshotExpectedRows.TryGetValue(table.Schema.Id, out long e) ? e : null;
            long? loaded = _snapshotLoadedRows.TryGetValue(table.Schema.Id, out long l) ? l : null;
            tableReports.Add(new DatabaseRescueTableReport(table.Schema.Name, table.Count, expected, loaded));
        }

        bool partial = _snapshotFileName is not null && _snapshotDamages.Exists(d => string.Equals(d.FileName, _snapshotFileName, StringComparison.Ordinal));
        return new DatabaseRescueReport(
            _snapshotFileName,
            _snapshotLsn,
            partial,
            new LogSequenceNumber(_firstReplayedLsn),
            new LogSequenceNumber(_lastReplayedLsn),
            _replayedCommitCount,
            recoveredLsn,
            damages,
            tableReports,
            _coveredSegments,
            _commitlessTailSegments);
    }
}