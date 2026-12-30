// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Snapshots;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Non-generic internal table storage contract for WAL, snapshots, rollback, and commit serialization.
/// </summary>
internal interface ITableStorage : IDisposable
{
    ushort Ordinal { get; }

    TableSchema Schema { get; }

    int Count { get; }

    ulong NextAutoIncrementValue { get; }

    void SetNextAutoIncrementValue(ulong value);

    int GetCommittedRowSize(RowAddress address, int deletedSavedRowIndex);

    void WriteCommittedRow(ref DataWriter writer, RowAddress address, int deletedSavedRowIndex);

    int GetSnapshotPayloadSize(out int rowCount);

    void WriteSnapshotRows(ref DataWriter writer);

    void WriteSnapshotStream(SnapshotChunkWriter writer);

    void ReadSnapshotStream(SnapshotChunkReader reader, int rowCount, ulong nextAutoIncrementValue);

    void ReadSnapshotStreamCompatible(SnapshotChunkReader reader, int rowCount, ulong nextAutoIncrementValue, ReadOnlySpan<ColumnSchema> sourceColumns);

    void BindForeignKeys(Dictionary<TableId, ITableStorage> tables);

    void ApplyWalOperation(ChangeAction action, ReadOnlySpan<byte> rowBytes);

    void UndoInsert(RowAddress address);

    void UndoUpdate(RowAddress address, int savedRowIndex);

    void UndoDelete(RowAddress address, int savedRowIndex);

    void ResetTransactionScratch();

    void ClearAll();
}
