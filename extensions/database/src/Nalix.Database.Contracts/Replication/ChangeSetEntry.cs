// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Represents a single committed row mutation within a logical replication batch.
/// </summary>
public readonly struct ChangeSetEntry
{
    /// <summary>
    /// Gets the target table identifier.
    /// </summary>
    public TableId TableId { get; }

    /// <summary>
    /// Gets the mutation action kind.
    /// </summary>
    public ReplicationAction Action { get; }

    /// <summary>
    /// Gets the inline wire-encoded row payload.
    /// </summary>
    public ReadOnlyMemory<byte> RowWireBytes { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ChangeSetEntry"/> struct.
    /// </summary>
    /// <param name="tableId">The target table identifier.</param>
    /// <param name="action">The mutation action kind.</param>
    /// <param name="rowWireBytes">The inline wire-encoded row payload.</param>
    public ChangeSetEntry(TableId tableId, ReplicationAction action, ReadOnlyMemory<byte> rowWireBytes)
    {
        this.TableId = tableId;
        this.Action = action;
        this.RowWireBytes = rowWireBytes;
    }
}
