// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Identifies the mutation kind recorded in a WAL commit or replication change batch.
/// </summary>
public enum ChangeAction : byte
{
    /// <summary>
    /// No effective mutation.
    /// </summary>
    None = 0,

    /// <summary>
    /// A new row was inserted.
    /// </summary>
    Insert = 1,

    /// <summary>
    /// An existing row was updated.
    /// </summary>
    Update = 2,

    /// <summary>
    /// An existing row was deleted.
    /// </summary>
    Delete = 3
}
