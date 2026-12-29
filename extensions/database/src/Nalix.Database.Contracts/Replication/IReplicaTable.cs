// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Contracts.Replication;

internal interface IReplicaTable
{
    TableId TableId { get; }

    void StageSnapshotRows(IReadOnlyList<ReadOnlyMemory<byte>> rows);

    void CommitSnapshot();

    void PreApply(ReplicationAction action, ReadOnlySpan<byte> rowWireBytes);

    void ApplyStaged();

    void PostApply();
}
