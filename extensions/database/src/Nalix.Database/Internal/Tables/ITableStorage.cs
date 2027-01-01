// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Collections;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Subscriptions;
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

    uint MutationVersion { get; }

    ulong NextAutoIncrementValue { get; }

    void SetNextAutoIncrementValue(ulong value);

    int GetCommittedRowSize(RowAddress address, int deletedSavedRowIndex);

    void WriteCommittedRow(ref DataWriter writer, RowAddress address, int deletedSavedRowIndex);

    int GetSnapshotPayloadSize(out int rowCount);

    void WriteSnapshotRows(ref DataWriter writer);

    void WriteSnapshotStream(SnapshotChunkWriter writer);

    void ReadSnapshotStream(
        SnapshotChunkReader reader,
        int rowCount,
        ulong nextAutoIncrementValue,
        bool verifyPagesOnOpen = true,
        RescueRecorder? rescue = null);

    void ReadSnapshotStreamCompatible(
        SnapshotChunkReader reader,
        int rowCount,
        ulong nextAutoIncrementValue,
        ReadOnlySpan<ColumnSchema> sourceColumns,
        bool verifyPagesOnOpen = true,
        RescueRecorder? rescue = null);

    /// <summary>
    /// Gets a value indicating whether this Tiered table can persist on-disk indexes in a snapshot but currently
    /// holds its indexes only in RAM (for example after schema evolution added or changed an index).
    /// </summary>
    bool NeedsDiskIndexUpgrade { get; }

    /// <summary>
    /// Gets a value indicating whether the last snapshot write recorded page blocks that are waiting to be adopted
    /// once the snapshot file is committed.
    /// </summary>
    bool HasPendingSnapshotPages { get; }

    /// <summary>
    /// Gets a value indicating whether this table has not mutated since its pending snapshot blocks were captured.
    /// </summary>
    bool CanAdoptPendingSnapshotPages { get; }

    /// <summary>
    /// Points the pages of a Tiered table at their blocks in the just committed snapshot <paramref name="source"/>.
    /// </summary>
    void AdoptCommittedSnapshot(SnapshotPageSource source);

    /// <summary>
    /// Discards any pending page-block directory recorded for a snapshot write that failed before commit.
    /// </summary>
    void ClearPendingSnapshotPages();

    void BindForeignKeys(Dictionary<TableId, ITableStorage> tables);

    void ApplyWalOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowBytes,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade);

    /// <summary>
    /// Applies a logged change whose predecessors are missing. A row that would break a unique index, because the change that
    /// freed the value was lost, is left out.
    /// </summary>
    /// <returns><see langword="false"/> when the row was left out.</returns>
    bool TrySalvageWalOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowBytes,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade);

    void PrepareWalBatchOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowPayload,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade);

    void CommitWalBatchOperation(
        ChangeAction action,
        ReadOnlySpan<byte> rowPayload,
        uint writerSchemaHash,
        ColumnSchema[] writerColumns,
        bool allowAutomaticSchemaUpgrade);

    void UndoInsert(RowAddress address);

    void UndoUpdate(RowAddress address, int savedRowIndex);

    void UndoDelete(RowAddress address, int savedRowIndex);

    void ResetTransactionScratch();

    void ClearAll();

    void BindTieredStorage(TieredStorageManager manager, bool compressSwap);

    void CollectTieredEvictionCandidates(ref PooledValueBuffer<TieredPageCandidate> candidates, int minResidentPagesToKeep);

    bool TryEvictPage(uint pageId, bool hasActiveReaders, bool canWriteSwap);

    void CollectReferencedBlobs(HashSet<BlobId> liveBlobs);

    IMvccTableSnapshot CaptureMvccSnapshot();

    ITableSubscriptionHub? SubscriptionHub { get; }

    long EstimateIndexResidentBytes();

    int EvictCachedDiskIndexBlocks();

    void VerifyTieredIntegrity();
}
