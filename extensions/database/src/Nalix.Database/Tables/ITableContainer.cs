// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Contracts.Replication;

namespace Nalix.Database.Tables;

/// <summary>
/// Non-generic storage container contract used by transaction rollback, WAL replay, and snapshot serialization.
/// </summary>
internal interface ITableContainer : IDisposable
{
    TableSchema Schema { get; }

    int Count { get; }

    ulong NextAutoIncrementValue { get; }

    void SetNextAutoIncrementValue(ulong value);

    byte[] SerializeRowWire(RowAddress address);

    void ApplyWalOperation(ReplicationAction action, ReadOnlySpan<byte> rowWireBytes);

    void ExportSnapshotRows(List<byte[]> destinationRows);

    void ImportSnapshotRows(IReadOnlyList<byte[]> rows, ulong nextAutoIncrementValue);

    void ClearAll();

    void UndoInsert(RowAddress address);

    void UndoUpdate(RowAddress address, ReadOnlySpan<byte> oldFixedBytes);

    void UndoDelete(RowAddress address, ReadOnlySpan<byte> oldFixedBytes);
}
