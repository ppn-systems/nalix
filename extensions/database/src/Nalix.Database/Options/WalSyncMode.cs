// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Options;

/// <summary>
/// Specifies how Write-Ahead Log (WAL) frames are flushed to the underlying storage device on commit.
/// </summary>
public enum WalSyncMode : byte
{
    /// <summary>
    /// Writes and flushes each committed transaction synchronously to durable storage before returning.
    /// </summary>
    FlushPerCommit = 0,

    /// <summary>
    /// Appends committed transactions into a pooled write buffer in memory and flushes in batches when full
    /// or on a recurring <c>TaskManager</c> interval.
    /// </summary>
    Buffered = 1,

    /// <summary>
    /// Disables Write-Ahead Log serialization and disk I/O for pure volatile in-memory state.
    /// </summary>
    Disabled = 2
}
