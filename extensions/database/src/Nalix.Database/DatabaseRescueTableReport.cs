// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database;

/// <summary>
/// Describes how many rows of one table were recovered by a rescue open.
/// </summary>
public sealed class DatabaseRescueTableReport
{
    internal DatabaseRescueTableReport(string tableName, long rowCount, long? snapshotRowsExpected, long? snapshotRowsLoaded)
    {
        this.TableName = tableName;
        this.RowCount = rowCount;
        this.SnapshotRowsExpected = snapshotRowsExpected;
        this.SnapshotRowsLoaded = snapshotRowsLoaded;
    }

    /// <summary>
    /// Gets the table name.
    /// </summary>
    public string TableName { get; }

    /// <summary>
    /// Gets the number of rows readable from the rescued view after the snapshot and the log were applied.
    /// </summary>
    public long RowCount { get; }

    /// <summary>
    /// Gets the number of rows the used snapshot declares for this table, or <see langword="null"/> when no snapshot
    /// was used or the damage made the table header unreadable.
    /// </summary>
    public long? SnapshotRowsExpected { get; }

    /// <summary>
    /// Gets the number of rows actually read from the used snapshot for this table, or <see langword="null"/> when
    /// the table was not reached. A value below <see cref="SnapshotRowsExpected"/> means the table is incomplete.
    /// </summary>
    public long? SnapshotRowsLoaded { get; }
}