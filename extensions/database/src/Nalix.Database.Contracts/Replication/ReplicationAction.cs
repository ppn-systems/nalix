// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Identifies the row mutation kind emitted by logical replication.
/// </summary>
public enum ReplicationAction : byte
{
    /// <summary>
    /// A new row was inserted into the replicated view or table.
    /// </summary>
    Insert = 1,

    /// <summary>
    /// An existing row in the replicated view or table was modified.
    /// </summary>
    Update = 2,

    /// <summary>
    /// A row was removed from the replicated view or table.
    /// </summary>
    Delete = 3
}
