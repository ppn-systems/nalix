// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Rescue;

/// <summary>
/// Collects what a read-only rescue open used and skipped. Its presence switches the recovery code paths
/// (snapshot loading, WAL replay) from "refuse or repair" to "record and keep going".
/// </summary>
internal sealed class RescueRecorder
{
    private readonly List<DatabaseRescueDamage> _snapshotDamages = [];
    private readonly Dictionary<TableId, long> _snapshotExpectedRows = [];
    private readonly Dictionary<TableId, long> _snapshotLoadedRows = [];
    private readonly List<string> _coveredSegments = [];
    private readonly List<string> _commitlessSegments = [];
    private readonly List<DatabaseRescueDamage> _walDamages = [];
    private string? _snapshotFileName;
    private LogSequenceNumber _snapshotLsn;
    private ulong _firstReplayedLsn;
    private ulong _lastReplayedLsn;
    private long _replayedCommitCount;
    private long _salvagedCommitCount;
    private long _conflictingRowCount;

    /// <summary>Gets a value indicating whether intact commits behind a gap of the log are wanted.</summary>
    public bool IncludesCommitsBehindDamage { get; init; }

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

    /// <summary>
    /// Determines whether a rescue open passes over what <paramref name="exception"/> describes: damage, and also a file that
    /// declares an unsupported version, because a wiped version field looks the same and a rescue open changes nothing.
    /// </summary>
    public static bool IsPassedOver(Exception exception)
        => IsDamage(exception) ||
           exception is DatabaseEncryptionException { ErrorCode: DatabaseEncryptionErrorCode.UnsupportedFormatVersion };

    public void NoteCoveredSegment(string fileName) => _coveredSegments.Add(fileName);

    public void NoteCommitlessSegment(string fileName) => _commitlessSegments.Add(fileName);

    public void NoteReplayedCommit(LogSequenceNumber lsn)
    {
        if (_replayedCommitCount++ == 0)
        {
            _firstReplayedLsn = lsn.Value;
        }

        _lastReplayedLsn = lsn.Value;
    }

    public void NoteSalvagedCommit() => _salvagedCommitCount++;

    public void NoteConflictingRow() => _conflictingRowCount++;

    /// <param name="fileName">The damaged segment.</param>
    /// <param name="offset">Where the damage begins.</param>
    /// <param name="length">The bytes from there to the end of the file, when known.</param>
    /// <param name="firstLostLsn">The first commit that is missing, or <see langword="null"/> when it is not known whether one is.</param>
    /// <param name="reason">A human-readable description.</param>
    /// <param name="lostCommits">The number of missing commits, or <see langword="null"/> when it is not known.</param>
    public void RecordWalDamage(
        string fileName,
        long offset,
        long? length,
        LogSequenceNumber? firstLostLsn,
        string reason,
        long? lostCommits)
        => _walDamages.Add(new DatabaseRescueDamage(DatabaseRescueDamageKind.Wal, fileName, offset, reason)
        {
            Length = length,
            FirstLostLsn = firstLostLsn,
            LostCommitCount = lostCommits,
        });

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
        List<DatabaseRescueDamage> damages = [.. _snapshotDamages, .. _walDamages];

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
            _commitlessSegments)
        {
            CommitsAppliedBehindDamage = _salvagedCommitCount,
            RowsSkippedBehindDamage = _conflictingRowCount,
        };
    }
}