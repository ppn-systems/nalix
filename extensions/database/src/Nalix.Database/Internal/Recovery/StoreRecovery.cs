// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Wal;
using Nalix.Database.Options;

namespace Nalix.Database.Internal.Recovery;

/// <summary>
/// Brings the tables of a store that is being opened to its last commit: from the newest usable snapshot and the log behind it.
/// </summary>
internal sealed class StoreRecovery(
    TableDirectory tables,
    SnapshotStore snapshots,
    WriteAheadLog wal,
    TieredStorageManager tieredManager,
    DatabaseOptions options,
    RescueRecorder? rescue) : IWalReplayTarget
{
    /// <summary>Gets the commit that the snapshot holds. Zero when there was none to load.</summary>
    public LogSequenceNumber SnapshotLsn { get; private set; }

    /// <summary>Gets the last commit that was recovered.</summary>
    public LogSequenceNumber CurrentLsn { get; private set; }

    public TimeSpan SnapshotLoadTime { get; private set; }

    public TimeSpan WalReplayTime { get; private set; }

    public TimeSpan TieredEvictTime { get; private set; }

    public void Run()
    {
        // First LSN the WAL can replay. Commits that touched only ephemeral tables consume an LSN without a
        // WAL frame, so this comes from the first segment's continuity anchor rather than its base LSN.
        LogSequenceNumber earliestWalLsn = wal.GetReplayCoverageStartLsn();
        tieredManager.DamagedPages.BeginOpen();

        long phaseStart = Stopwatch.GetTimestamp();
        if (snapshots.TryLoadLatestValidSnapshot(
            tables.AsDictionary,
            earliestWalLsn,
            options.AllowAutomaticSchemaUpgrade,
            options.SchemaVersion,
            out LogSequenceNumber snapshotLsn,
            options.VerifyTieredPagesOnOpen,
            rescue))
        {
            this.SnapshotLsn = snapshotLsn;
            this.CurrentLsn = snapshotLsn;
        }

        this.SnapshotLoadTime = Stopwatch.GetElapsedTime(phaseStart);
        phaseStart = Stopwatch.GetTimestamp();
        wal.ReplayFrom(this.SnapshotLsn, snapshots.NewestLsn, this, rescue);
        this.WalReplayTime = Stopwatch.GetElapsedTime(phaseStart);

        tieredManager.DamagedPages.EndOpen((tableId, pageId) => this.ResolvePersistentTable(tableId)?.RecheckDamage(pageId));
        phaseStart = Stopwatch.GetTimestamp();
        if (rescue is null)
        {
            tieredManager.EvictIfOverBudget();
        }

        this.TieredEvictTime = Stopwatch.GetElapsedTime(phaseStart);
    }

    public void Replay(in WalOperation operation, WalReplayStep step)
    {
        if (this.ResolvePersistentTable(operation.TableId) is not { } table)
        {
            return;
        }

        bool allowSchemaUpgrade = options.AllowAutomaticSchemaUpgrade;
        switch (step)
        {
            case WalReplayStep.Prepare:
                table.PrepareWalBatchOperation(in operation, allowSchemaUpgrade);
                break;

            case WalReplayStep.Commit:
                table.CommitWalBatchOperation(in operation, allowSchemaUpgrade);
                break;

            case WalReplayStep.Salvage:
                if (!table.TrySalvageWalOperation(in operation, allowSchemaUpgrade))
                {
                    rescue?.NoteConflictingRow();
                }

                break;

            case WalReplayStep.Apply:
            default:
                table.ApplyWalOperation(in operation, allowSchemaUpgrade);
                break;
        }
    }

    public void CompleteCommit(LogSequenceNumber lsn)
    {
        this.CurrentLsn = lsn;
        rescue?.NoteReplayedCommit(lsn);
    }

    private ITableStorage? ResolvePersistentTable(TableId tableId)
    {
        if (!tables.TryGetValue(tableId, out ITableStorage? table))
        {
            throw new DatabaseSchemaMismatchException($"WAL contains operations for unregistered table 0x{tableId.Value:X8}.");
        }

        return table.Schema.IsEphemeral ? null : table;
    }
}
