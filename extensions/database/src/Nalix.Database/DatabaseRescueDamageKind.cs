// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database;

/// <summary>
/// Identifies which persisted structure a <see cref="DatabaseRescueDamage"/> was found in.
/// </summary>
public enum DatabaseRescueDamageKind
{
    /// <summary>
    /// The damage is in a write-ahead log segment; commits at and after it were not applied.
    /// </summary>
    Wal = 0,

    /// <summary>
    /// The damage is in a snapshot file; rows stored at and after it could not be read.
    /// </summary>
    Snapshot = 1,
}