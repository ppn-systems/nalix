// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Locking;
using Nalix.Database.Internal.Migrations;
using Nalix.Database.Internal.Recovery;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Migrations;
using Nalix.Database.Mvcc;
using Nalix.Database.Options;

namespace Nalix.Database;

public sealed partial class DatabaseDataSource
{
    internal void ConfigurePreRecoveryMigrations(IReadOnlyList<IDatabaseMigration> migrations, bool enableAutomaticSchemaUpgrade)
    {
        if (migrations.Count == 0)
        {
            return;
        }

        lock (_ioGate)
        {
            _migrator.Register(migrations);
        }

        if (enableAutomaticSchemaUpgrade)
        {
            this.Options.AllowAutomaticSchemaUpgrade = true;
        }
    }

    /// <summary>
    /// Applies any pending registered <see cref="IDatabaseMigration"/> steps atomically and records them in <see cref="MigrationHistoryRow"/>.
    /// </summary>
    /// <returns>The number of migrations applied.</returns>
    public int Migrate()
    {
        int appliedCount;
        using (this.EnterExclusive())
        {
            appliedCount = _migrator.ApplyPending();
        }

        if (appliedCount > 0)
        {
            this.PublishCommittedDeltas();
        }

        return appliedCount;
    }

    /// <summary>
    /// Returns the ordered list of migration identifiers that have already been applied to this database.
    /// </summary>
    /// <returns>The applied migration identifiers.</returns>
    public IReadOnlyList<string> GetAppliedMigrations()
        => this.Read(DatabaseMigrator.GetApplied);

    /// <summary>
    /// Returns the ordered list of registered migration identifiers that have not yet been applied.
    /// </summary>
    /// <returns>The pending migration identifiers.</returns>
    public IReadOnlyList<string> GetPendingMigrations()
    {
        using ReadScope scope = this.EnterRead();
        return _migrator.IsEmpty ? [] : _migrator.GetPending(new ReadOnlySnapshot(_tables, this));
    }

    private void RecoverState()
    {
        if (this.Options.SyncMode == WalSyncMode.Disabled)
        {
            return;
        }

        StoreRecovery recovery = new(_tables, _snapshots, _wal, _tieredManager, this.Options, _rescue);
        recovery.Run();
        _currentLsn = recovery.CurrentLsn;
        Volatile.Write(ref _currentLsnValue, recovery.CurrentLsn.Value);
        Volatile.Write(ref _checkpointedLsnValue, recovery.SnapshotLsn.Value);
        _openSnapshotLoadTime = recovery.SnapshotLoadTime;
        _openWalReplayTime = recovery.WalReplayTime;
        _openTieredEvictTime = recovery.TieredEvictTime;
    }

    internal DatabaseRescueReport CreateRescueReport()
    {
        if (_rescue is null)
        {
            throw new InvalidOperationException("Only a data source created by a rescue open has a rescue report.");
        }

        return _rescue.CreateReport(_orderedTables, this.CurrentLsn);
    }

    internal HashSet<BlobId> CollectReferencedBlobs(TableId except)
    {
        HashSet<BlobId> blobs = [];
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            if (_orderedTables[i].Schema.Id != except)
            {
                _orderedTables[i].CollectReferencedBlobs(blobs);
            }
        }

        return blobs;
    }

    /// <summary>
    /// Verifies the checksums of every evicted <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/>
    /// snapshot page block, swap image, and on-disk index leaf block without loading them into resident memory.
    /// </summary>
    /// <remarks>
    /// Useful when the database was opened with <see cref="DatabaseOptions.VerifyTieredPagesOnOpen"/> set to
    /// <see langword="false"/> and the application wants to run a full integrity check on demand. It reads on behind damage, so
    /// <see cref="DamagedPages"/> is complete when it throws.
    /// </remarks>
    /// <exception cref="DatabasePageDamagedException">A page or an index block is damaged.</exception>
    public void VerifyTieredIntegrity()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        this.ThrowIfStateLockHeld();

        using ReadScope scope = this.EnterRead();
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            if (_orderedTables[i].Schema.EvictionPolicy == Abstractions.Attributes.TableEvictionPolicy.Tiered &&
                !_orderedTables[i].Schema.IsEphemeral)
            {
                _orderedTables[i].VerifyTieredIntegrity();
            }
        }
    }

    /// <summary>
    /// Gives up the rows on the damaged pages of <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> tables and
    /// writes a checkpoint without them, after which the store works as before.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rows cannot be read, so they are lost for good. Read <see cref="DamagedPages"/> first to learn which keys they had, for
    /// example to load them again from their source. An older snapshot may still have them, see
    /// <see cref="DatabaseDataSourceBuilder.OpenRescue()"/>. Damaged index blocks cost no rows: the indexes are built again.
    /// </para>
    /// <para>
    /// The call reads every page that is not in memory, and no reader or writer runs meanwhile. Subscriptions are not told about
    /// the lost rows, and rows of other tables that refer to one of them stay. If the checkpoint fails, the exception is passed on
    /// and the rows are back after a restart as damaged pages: call the method again before writing rows with the same keys.
    /// </para>
    /// </remarks>
    /// <returns>The number of rows lost. <c>0</c> when nothing was damaged or only index blocks were.</returns>
    public int DropDamagedPages()
    {
        using ExclusiveScope scope = this.EnterExclusive();
        _undoLog.ThrowIfFailed();

        int lostRows = 0;
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            ITableStorage table = _orderedTables[i];
            if (table.FindDamagedPages() is { } damagedPages)
            {
                // Left open when it throws: the table then has no complete index, and nothing may be written from it.
                _undoLog.BeginRowChange();
                lostRows += table.DiscardPages(damagedPages);
                _undoLog.EndRowChange();
            }
        }

        if (!_tieredManager.DamagedPages.IsEmpty)
        {
            _ = this.CreateSnapshotCore(this.Options.RetainedSnapshotCount, pruneWalSegments: true, holdsWriteLock: true);
        }

        return lostRows;
    }

    /// <summary>
    /// Captures a lock-free Copy-on-Write <see cref="MvccSnapshot"/> at the current committed LSN,
    /// allowing long-running analytics queries to execute without blocking concurrent writers.
    /// </summary>
    /// <returns>An owned <see cref="MvccSnapshot"/> that must be disposed when finished.</returns>
    public MvccSnapshot CaptureMvccSnapshot()
    {
        using ReadScope scope = this.EnterRead();

        IMvccTableSnapshot[] tables = new IMvccTableSnapshot[_orderedTables.Length];
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            tables[i] = _orderedTables[i].CaptureMvccSnapshot();
        }

        return new MvccSnapshot(_currentLsn, tables);
    }

    /// <summary>
    /// Seeks directly via WAL <c>.idx</c> offset indexes and streams committed WAL frames strictly after <paramref name="afterLsn"/>.
    /// Commits whose log a snapshot has already pruned are not streamed; a gap that damage left in the log throws.
    /// </summary>
    /// <param name="afterLsn">The exclusive lower-bound log sequence number.</param>
    /// <param name="callback">Callback invoked for each committed WAL frame.</param>
    /// <returns>The number of committed WAL frames replayed.</returns>
    public int ReplayCommitsFrom(LogSequenceNumber afterLsn, WalCommitReplayCallback callback)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        this.ThrowIfStateLockHeld();
        ArgumentNullException.ThrowIfNull(callback);

        lock (_ioGate)
        {
            return _wal.StreamCommitsFrom(afterLsn, callback);
        }
    }

    /// <summary>
    /// Enters the read lock to register a subscription, so that no commit falls between the rows it starts with and its first change.
    /// </summary>
    internal ReadScope EnterSubscriptionRegistration<TRow>(out IRowTableStorage<TRow> table, out LogSequenceNumber currentLsn)
        where TRow : struct, Abstractions.Schema.ITableRow<TRow>
    {
        ReadScope scope = this.EnterRead();
        if (!_tables.TryGetValue(TRow.Schema.Id, out ITableStorage? storage) ||
            storage is not IRowTableStorage<TRow> typed)
        {
            scope.Dispose();
            throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
        }

        table = typed;
        currentLsn = _currentLsn;
        return scope;
    }
}
