// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Files;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Migrations;
using Nalix.Database.Mvcc;
using Nalix.Database.Options;
using Nalix.Framework.Memory.Pools;

namespace Nalix.Database;

public sealed partial class DatabaseDataSource
{
    internal void ConfigurePreRecoveryMigrations(IReadOnlyList<IDatabaseMigration> migrations, bool enableAutomaticSchemaUpgrade)
    {
        if (migrations.Count == 0)
        {
            return;
        }

        this.RegisterAdditionalMigrations(migrations);
        if (enableAutomaticSchemaUpgrade)
        {
            this.Options.AllowAutomaticSchemaUpgrade = true;
        }
    }

    internal void RegisterAdditionalMigrations(IReadOnlyList<IDatabaseMigration> migrations)
    {
        if (migrations.Count == 0)
        {
            return;
        }

        lock (_ioGate)
        {
            for (int i = 0; i < migrations.Count; i++)
            {
                IDatabaseMigration m = migrations[i];
                bool exists = false;
                for (int j = 0; j < _migrations.Count; j++)
                {
                    if (string.Equals(_migrations[j].MigrationId, m.MigrationId, StringComparison.Ordinal))
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                {
                    _migrations.Add(m);
                }
            }
        }
    }

    /// <summary>
    /// Applies any pending registered <see cref="IDatabaseMigration"/> steps atomically and records them in <see cref="MigrationHistoryRow"/>.
    /// </summary>
    /// <returns>The number of migrations applied.</returns>
    public int Migrate()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        this.ThrowIfReadOnly();
        this.ThrowIfStateLockHeld();

        int appliedCount = 0;
        lock (_ioGate)
        {
            _stateLock.EnterWriteLock();
            try
            {
                ObjectDisposedException.ThrowIf(this.IsDisposed, this);

                if (_migrations.Count == 0)
                {
                    return 0;
                }

                if (!_tables.ContainsKey(MigrationHistoryRow.Schema.Id))
                {
                    throw new InvalidOperationException("MigrationHistoryRow must be registered to execute migrations.");
                }

                for (int i = 0; i < _migrations.Count; i++)
                {
                    IDatabaseMigration migration = _migrations[i];
                    bool applied = this.ExecuteTransactionCore((migration, _timeProvider), static (tx, state) =>
                    {
                        TableSet<string, MigrationHistoryRow> history = tx.Table<string, MigrationHistoryRow>();
                        if (history.ContainsKey(state.migration.MigrationId))
                        {
                            return false;
                        }

                        state.migration.Up(tx);
                        _ = history.Insert(new MigrationHistoryRow
                        {
                            MigrationId = state.migration.MigrationId,
                            AppliedAtUnixMs = state._timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                            Description = state.migration.Description
                        });
                        return true;
                    }, deferDiskFlush: false, out _);

                    if (applied)
                    {
                        appliedCount++;
                    }
                }
            }
            finally
            {
                _stateLock.ExitWriteLock();
            }
        }

        if (appliedCount > 0)
        {
            this.Subscriptions.FlushCommittedDeltas(_orderedTables);
        }

        return appliedCount;
    }

    /// <summary>
    /// Returns the ordered list of migration identifiers that have already been applied to this database.
    /// </summary>
    /// <returns>The applied migration identifiers.</returns>
    public IReadOnlyList<string> GetAppliedMigrations()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        return this.Read(static snap =>
        {
            List<MigrationHistoryRow> rows = ListPool<MigrationHistoryRow>.Instance.Rent();
            try
            {
                foreach (MigrationHistoryRow row in snap.Scan<string, MigrationHistoryRow>())
                {
                    rows.Add(row);
                }

                rows.Sort(static (a, b) =>
                {
                    int cmp = a.AppliedAtUnixMs.CompareTo(b.AppliedAtUnixMs);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.MigrationId, b.MigrationId);
                });

                string[] ids = new string[rows.Count];
                for (int i = 0; i < rows.Count; i++)
                {
                    ids[i] = rows[i].MigrationId;
                }

                return ids;
            }
            finally
            {
                ListPool<MigrationHistoryRow>.Instance.Return(rows);
            }
        });
    }

    /// <summary>
    /// Returns the ordered list of registered migration identifiers that have not yet been applied.
    /// </summary>
    /// <returns>The pending migration identifiers.</returns>
    public IReadOnlyList<string> GetPendingMigrations()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        _stateLock.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            _undoLog.ThrowIfFailed();

            if (_migrations.Count == 0)
            {
                return [];
            }

            ReadOnlySnapshot snap = new(_tables, this);
            List<string> pending = ListPool<string>.Instance.Rent(_migrations.Count);
            try
            {
                for (int i = 0; i < _migrations.Count; i++)
                {
                    string id = _migrations[i].MigrationId;
                    if (!snap.TryFindByKey<string, MigrationHistoryRow>(id, out _))
                    {
                        pending.Add(id);
                    }
                }

                return [.. pending];
            }
            finally
            {
                ListPool<string>.Instance.Return(pending);
            }
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    private void RecoverState()
    {
        if (this.Options.SyncMode == WalSyncMode.Disabled)
        {
            return;
        }

        // First LSN the WAL can replay. Commits that touched only ephemeral tables consume an LSN without a
        // WAL frame, so this comes from the first segment's continuity anchor rather than its base LSN.
        LogSequenceNumber earliestWalLsn = _wal.GetReplayCoverageStartLsn();
        _tieredManager.DamagedPages.BeginOpen();

        LogSequenceNumber afterLsn = LogSequenceNumber.Zero;
        long phaseStart = Stopwatch.GetTimestamp();
        if (_snapshots.TryLoadLatestValidSnapshot(
            _tables.AsDictionary,
            earliestWalLsn,
            this.Options.AllowAutomaticSchemaUpgrade,
            this.Options.SchemaVersion,
            out LogSequenceNumber snapshotLsn,
            this.Options.VerifyTieredPagesOnOpen,
            _rescue))
        {
            afterLsn = snapshotLsn;
            _currentLsn = snapshotLsn;
            Volatile.Write(ref _currentLsnValue, snapshotLsn.Value);
            Volatile.Write(ref _checkpointedLsnValue, snapshotLsn.Value);
        }

        _openSnapshotLoadTime = Stopwatch.GetElapsedTime(phaseStart);
        phaseStart = Stopwatch.GetTimestamp();
        _wal.ReplayFrom(
            afterLsn,
            _snapshots.NewestLsn,
            commitLsn =>
            {
                _currentLsn = commitLsn;
                Volatile.Write(ref _currentLsnValue, commitLsn.Value);
                _rescue?.NoteReplayedCommit(commitLsn);
            },
            (tableId, action, rowBytes, writerSchemaHash, writerColumns) =>
            {
                ITableStorage? storage = this.ResolveReplayTable(tableId);
                storage?.ApplyWalOperation(
                    action,
                    rowBytes,
                    writerSchemaHash,
                    writerColumns,
                    this.Options.AllowAutomaticSchemaUpgrade);
            },
            onPrepareBatchOperation: (tableId, action, rowBytes, writerSchemaHash, writerColumns) =>
            {
                ITableStorage? storage = this.ResolveReplayTable(tableId);
                storage?.PrepareWalBatchOperation(
                    action,
                    rowBytes,
                    writerSchemaHash,
                    writerColumns,
                    this.Options.AllowAutomaticSchemaUpgrade);
            },
            onCommitBatchOperation: (tableId, action, rowBytes, writerSchemaHash, writerColumns) =>
            {
                ITableStorage? storage = this.ResolveReplayTable(tableId);
                storage?.CommitWalBatchOperation(
                    action,
                    rowBytes,
                    writerSchemaHash,
                    writerColumns,
                    this.Options.AllowAutomaticSchemaUpgrade);
            },
            onSalvagedOperation: (tableId, action, rowBytes, writerSchemaHash, writerColumns) =>
            {
                ITableStorage? storage = this.ResolveReplayTable(tableId);
                if (storage?.TrySalvageWalOperation(
                    action,
                    rowBytes,
                    writerSchemaHash,
                    writerColumns,
                    this.Options.AllowAutomaticSchemaUpgrade) == false)
                {
                    _rescue?.NoteConflictingRow();
                }
            },
            _rescue);

        _openWalReplayTime = Stopwatch.GetElapsedTime(phaseStart);
        _tieredManager.DamagedPages.EndOpen((tableId, pageId) => this.ResolveReplayTable(tableId)?.RecheckDamage(pageId));
        phaseStart = Stopwatch.GetTimestamp();
        if (_rescue is null)
        {
            _tieredManager.EvictIfOverBudget();
        }

        _openTieredEvictTime = Stopwatch.GetElapsedTime(phaseStart);
    }

    internal DatabaseRescueReport CreateRescueReport()
    {
        if (_rescue is null)
        {
            throw new InvalidOperationException("Only a data source created by a rescue open has a rescue report.");
        }

        return _rescue.CreateReport(_orderedTables, this.CurrentLsn);
    }

    private ITableStorage? ResolveReplayTable(TableId tableId)
    {
        if (!_tables.TryGetValue(tableId, out ITableStorage? storage))
        {
            throw new DatabaseSchemaMismatchException(
                $"WAL contains operations for unregistered table 0x{tableId.Value:X8}.");
        }

        return storage.Schema.IsEphemeral ? null : storage;
    }

    internal int ReadFileMetadataCount()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        if (_stateLock.IsReadLockHeld || _stateLock.IsWriteLockHeld)
        {
            return new ReadOnlySnapshot(_tables).Count<BlobId, StoredFileRow>();
        }

        return this.Read(static snap => snap.Count<BlobId, StoredFileRow>());
    }

    internal bool TryGetStoredFileRow(BlobId id, out StoredFileRow row)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        if (_stateLock.IsReadLockHeld || _stateLock.IsWriteLockHeld)
        {
            return new ReadOnlySnapshot(_tables).TryFindByKey(id, out row);
        }

        (bool found, StoredFileRow info) = this.Read(id, static (snap, key) =>
        {
            bool ok = snap.TryFindByKey(key, out StoredFileRow foundRow);
            return (ok, foundRow);
        });

        row = info;
        return found;
    }

    internal void UpsertStoredFileRow(
        BlobId id,
        long sizeBytes,
        long storedSizeBytes,
        bool isCompressed,
        long nowUnixMs,
        string name)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        if (_stateLock.IsWriteLockHeld)
        {
            DatabaseTransaction tx = new(_tables, _undoLog, _changeLog, _timeProvider);
            UpsertStoredFileCore(tx, (id, sizeBytes, storedSizeBytes, isCompressed, nowUnixMs, name));
            return;
        }

        _ = this.ExecuteTransaction(
            (id, sizeBytes, storedSizeBytes, isCompressed, nowUnixMs, name),
            static (tx, s) => UpsertStoredFileCore(tx, s));
    }

    internal bool DeleteStoredFileRow(BlobId id)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        if (_stateLock.IsWriteLockHeld)
        {
            return new DatabaseTransaction(_tables, _undoLog, _changeLog, _timeProvider).Table<BlobId, StoredFileRow>().Delete(id);
        }

        return this.ExecuteTransaction(id, static (tx, key) => tx.Table<BlobId, StoredFileRow>().Delete(key), out _);
    }

    internal int ReclaimOrphanedFilesCore(TimeSpan gracePeriod)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        this.ThrowIfReadOnly();
        this.ThrowIfStateLockHeld();

        int reclaimed = 0;
        bool deletedRows = false;

        lock (_ioGate)
        {
            _stateLock.EnterWriteLock();
            try
            {
                ObjectDisposedException.ThrowIf(this.IsDisposed, this);
                _undoLog.ThrowIfFailed();

                HashSet<BlobId> liveBlobs = [];
                for (int i = 0; i < _orderedTables.Length; i++)
                {
                    if (_orderedTables[i].Schema.Id != StoredFileRow.Schema.Id)
                    {
                        _orderedTables[i].CollectReferencedBlobs(liveBlobs);
                    }
                }

                long nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                long cutoffMs = nowMs - (long)Math.Max(0.0, gracePeriod.TotalMilliseconds);

                List<BlobId> toDelete = ListPool<BlobId>.Instance.Rent();
                try
                {
                    ReadOnlySnapshot snap = new(_tables, this);
                    foreach (StoredFileRow row in snap.Scan<BlobId, StoredFileRow>())
                    {
                        if (!liveBlobs.Contains(row.Id) && row.LastReferencedAtUnixMs <= cutoffMs)
                        {
                            toDelete.Add(row.Id);
                        }
                    }

                    if (toDelete.Count > 0)
                    {
                        _ = this.ExecuteTransactionCore(toDelete, static (tx, ids) =>
                        {
                            TableSet<BlobId, StoredFileRow> files = tx.Table<BlobId, StoredFileRow>();
                            for (int i = 0; i < ids.Count; i++)
                            {
                                _ = files.Delete(ids[i]);
                            }

                            return 0;
                        }, deferDiskFlush: false, out _);

                        deletedRows = true;

                        for (int i = 0; i < toDelete.Count; i++)
                        {
                            string fileName = DatabaseFileStore.GetBlobFileName(toDelete[i]);
                            if (_storageDevice.FileExists(fileName))
                            {
                                _storageDevice.DeleteFile(fileName);
                            }

                            reclaimed++;
                        }
                    }

                    IReadOnlyList<string> diskFiles = _storageDevice.ListFiles();
                    for (int i = 0; i < diskFiles.Count; i++)
                    {
                        string fileName = diskFiles[i];
                        if (fileName.StartsWith("blob_", StringComparison.Ordinal) &&
                            fileName.EndsWith(".bin", StringComparison.Ordinal) &&
                            fileName.Length == 73 &&
                            BlobId.TryParse(fileName.AsSpan(5, 64), out BlobId diskBlobId) &&
                            !liveBlobs.Contains(diskBlobId) &&
                            !snap.TryFindByKey<BlobId, StoredFileRow>(diskBlobId, out _))
                        {
                            _storageDevice.DeleteFile(fileName);
                            reclaimed++;
                        }
                        else if (gracePeriod <= TimeSpan.Zero &&
                            fileName.StartsWith("spool_", StringComparison.Ordinal) &&
                            fileName.EndsWith(".tmp", StringComparison.Ordinal) &&
                            !this.Files.IsSpoolActive(fileName))
                        {
                            try
                            {
                                _storageDevice.DeleteFile(fileName);
                                reclaimed++;
                            }
                            catch (IOException)
                            {
                                // Another process's upload may hold an exclusive handle on its temp spool.
                            }
                        }
                    }
                }
                finally
                {
                    ListPool<BlobId>.Instance.Return(toDelete);
                }
            }
            finally
            {
                _stateLock.ExitWriteLock();
            }
        }

        if (deletedRows)
        {
            this.Subscriptions.FlushCommittedDeltas(_orderedTables);
        }

        return reclaimed;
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

        _stateLock.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                if (_orderedTables[i].Schema.EvictionPolicy == Abstractions.Attributes.TableEvictionPolicy.Tiered &&
                    !_orderedTables[i].Schema.IsEphemeral)
                {
                    _orderedTables[i].VerifyTieredIntegrity();
                }
            }
        }
        finally
        {
            _stateLock.ExitReadLock();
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
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        this.ThrowIfReadOnly();
        this.ThrowIfStateLockHeld();

        lock (_ioGate)
        {
            _stateLock.EnterWriteLock();
            try
            {
                ObjectDisposedException.ThrowIf(this.IsDisposed, this);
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
            finally
            {
                _stateLock.ExitWriteLock();
            }
        }
    }

    /// <summary>
    /// Captures a lock-free Copy-on-Write <see cref="MvccSnapshot"/> at the current committed LSN,
    /// allowing long-running analytics queries to execute without blocking concurrent writers.
    /// </summary>
    /// <returns>An owned <see cref="MvccSnapshot"/> that must be disposed when finished.</returns>
    public MvccSnapshot CaptureMvccSnapshot()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        _stateLock.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            _undoLog.ThrowIfFailed();

            IMvccTableSnapshot[] tables = new IMvccTableSnapshot[_orderedTables.Length];
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                tables[i] = _orderedTables[i].CaptureMvccSnapshot();
            }

            return new MvccSnapshot(_currentLsn, tables);
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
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

    internal void EnterSubscriptionRegistration<TRow>(out IRowTableStorage<TRow> table, out LogSequenceNumber currentLsn)
        where TRow : struct, Abstractions.Schema.ITableRow<TRow>
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        _stateLock.EnterReadLock();
        try
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            _undoLog.ThrowIfFailed();
            if (!_tables.TryGetValue(TRow.Schema.Id, out ITableStorage? storage) ||
                storage is not IRowTableStorage<TRow> typed)
            {
                throw new InvalidOperationException($"Table '{TRow.TableName}' is not registered on this DatabaseDataSource.");
            }

            table = typed;
            currentLsn = _currentLsn;
        }
        catch
        {
            _stateLock.ExitReadLock();
            throw;
        }
    }

    internal void ExitSubscriptionRegistration()
        => _stateLock.ExitReadLock();

    private static void UpsertStoredFileCore(
        DatabaseTransaction tx,
        (BlobId Id, long SizeBytes, long StoredSizeBytes, bool IsCompressed, long NowUnixMs, string Name) state)
    {
        TableSet<BlobId, StoredFileRow> table = tx.Table<BlobId, StoredFileRow>();
        if (table.TryFindByKey(state.Id, out StoredFileRow existing))
        {
            existing.LastReferencedAtUnixMs = state.NowUnixMs;
            if (string.IsNullOrEmpty(existing.Name) && !string.IsNullOrEmpty(state.Name))
            {
                existing.Name = state.Name;
            }

            _ = table.Update(in existing);
            return;
        }

        _ = table.Insert(new StoredFileRow
        {
            Id = state.Id,
            SizeBytes = state.SizeBytes,
            StoredSizeBytes = state.StoredSizeBytes,
            IsCompressed = state.IsCompressed,
            CreatedAtUnixMs = state.NowUnixMs,
            LastReferencedAtUnixMs = state.NowUnixMs,
            Name = state.Name
        });
    }
}
