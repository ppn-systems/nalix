// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Collections;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Transactions;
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

    void ApplyWalOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowBytes,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade);

    void UndoInsert(RowAddress address);

    void UndoUpdate(RowAddress address, int savedRowIndex);

    void UndoDelete(RowAddress address, int savedRowIndex);

    void ResetTransactionScratch();

    void ClearAll();

    void BindTieredStorage(IStorageDevice device, TieredStorageManager manager, bool compressSwap);

    void CollectTieredEvictionCandidates(ref PooledValueBuffer<TieredPageCandidate> candidates, int minResidentPagesToKeep);

    bool TryEvictPage(uint pageId);

    void CollectReferencedBlobs(HashSet<BlobId> liveBlobs);
}

/// <summary>
/// Row-typed internal table storage contract enabling single-<typeparamref name="TRow"/> snapshot and transaction operations
/// without requiring callers to repeat <c>TKey</c>.
/// </summary>
/// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
internal interface IRowTableStorage<TRow> : ITableStorage
    where TRow : struct, ITableRow<TRow>
{
    bool TryFindByUniqueIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row);

    int QueryByIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, Span<TRow> destination);

    TableRowCursor<TRow> Scan();

    IndexRowCursor<TRow> QueryIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value);

    RangeRowCursor<TRow, TColumn> QueryRange<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin,
        bool includeMax);

    int QueryTop<TColumn>(TableIndexHandle<TRow, TColumn> index, Span<TRow> destination, bool descending);

    int CopyAllTo(Span<TRow> destination);

    IReadOnlyList<TRow> QueryWhere(Predicate<TRow> predicate);

    TRow InsertRow(TRow row, UndoLog undoLog, ChangeLog changeLog);

    bool UpdateRow(in TRow row, UndoLog undoLog, ChangeLog changeLog);

    void UpsertRow(in TRow row, UndoLog undoLog, ChangeLog changeLog);

    bool DeleteRow(in TRow row, UndoLog undoLog, ChangeLog changeLog);

    void SeedIfAbsent(in TRow row, UndoLog undoLog, ChangeLog changeLog);
}
