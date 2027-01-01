// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database;

/// <summary>
/// Describes what a rescue open used and what it had to leave behind.
/// </summary>
public sealed class DatabaseRescueReport
{
    internal DatabaseRescueReport(
        string? snapshotFileName,
        LogSequenceNumber snapshotLsn,
        bool isSnapshotPartial,
        LogSequenceNumber replayedFromLsn,
        LogSequenceNumber replayedToLsn,
        long replayedCommitCount,
        LogSequenceNumber recoveredLsn,
        IReadOnlyList<DatabaseRescueDamage> damages,
        IReadOnlyList<DatabaseRescueTableReport> tables,
        IReadOnlyList<string> coveredSegments,
        IReadOnlyList<string> commitlessTailSegments)
    {
        this.CoveredSegments = coveredSegments;
        this.CommitlessTailSegments = commitlessTailSegments;
        this.SnapshotFileName = snapshotFileName;
        this.SnapshotLsn = snapshotLsn;
        this.IsSnapshotPartial = isSnapshotPartial;
        this.ReplayedFromLsn = replayedFromLsn;
        this.ReplayedToLsn = replayedToLsn;
        this.ReplayedCommitCount = replayedCommitCount;
        this.RecoveredLsn = recoveredLsn;
        this.Damages = damages;
        this.Tables = tables;
    }

    /// <summary>
    /// Gets a value indicating whether no damage was found, i.e. the rescued view equals what a normal open produces.
    /// Like a normal open, it cannot notice that the newest commits are missing when the end of the log was cut off or its
    /// newest file was deleted: that looks the same as a store that was never written further.
    /// </summary>
    public bool IsComplete => this.Damages.Count == 0;

    /// <summary>
    /// Gets the file name of the snapshot the rescued view was started from, or <see langword="null"/> when none was used.
    /// </summary>
    public string? SnapshotFileName { get; }

    /// <summary>
    /// Gets the LSN of the used snapshot (<see cref="LogSequenceNumber.Zero"/> when none was used).
    /// </summary>
    public LogSequenceNumber SnapshotLsn { get; }

    /// <summary>
    /// Gets a value indicating whether the used snapshot was only partially readable, so rows stored in its damaged parts are
    /// missing. In a snapshot of an older version, which has no directory at its end, all rows behind the first damage are.
    /// </summary>
    public bool IsSnapshotPartial { get; }

    /// <summary>
    /// Gets the first commit LSN applied from the write-ahead log (<see cref="LogSequenceNumber.Zero"/> when none).
    /// </summary>
    public LogSequenceNumber ReplayedFromLsn { get; }

    /// <summary>
    /// Gets the last commit LSN applied from the write-ahead log (<see cref="LogSequenceNumber.Zero"/> when none).
    /// </summary>
    public LogSequenceNumber ReplayedToLsn { get; }

    /// <summary>
    /// Gets the number of commits applied from the write-ahead log.
    /// </summary>
    public long ReplayedCommitCount { get; }

    /// <summary>
    /// Gets the LSN of the last state present in the rescued view. Everything after it was lost, except for the commits that
    /// <see cref="CommitsAppliedBehindDamage"/> counts.
    /// </summary>
    public LogSequenceNumber RecoveredLsn { get; }

    /// <summary>
    /// Gets the number of intact commits behind a gap of the write-ahead log that were applied too. It is zero unless
    /// <see cref="DatabaseRescueOptions.IncludeCommitsBehindDamage"/> was set. Above zero, the rescued view is not a state that
    /// the store ever had.
    /// </summary>
    public long CommitsAppliedBehindDamage { get; internal init; }

    /// <summary>
    /// Gets the number of rows in those commits that were left out because they would break a unique index.
    /// </summary>
    public long RowsSkippedBehindDamage { get; internal init; }

    /// <summary>
    /// Gets the damaged regions that were found; empty when <see cref="IsComplete"/> is <see langword="true"/>.
    /// </summary>
    public IReadOnlyList<DatabaseRescueDamage> Damages { get; }

    /// <summary>
    /// Gets the retained log segments that the used snapshot already covers; they were not opened and are not damage.
    /// </summary>
    public IReadOnlyList<string> CoveredSegments { get; }

    /// <summary>
    /// Gets log segments that never held a commit (a torn or empty preamble). They carry no data, so they are
    /// informational: they neither count as damage nor as lost commits, and a rescue open leaves them on disk.
    /// </summary>
    public IReadOnlyList<string> CommitlessTailSegments { get; }

    /// <summary>
    /// Gets the per-table recovery counts for every persistent table.
    /// </summary>
    public IReadOnlyList<DatabaseRescueTableReport> Tables { get; }
}