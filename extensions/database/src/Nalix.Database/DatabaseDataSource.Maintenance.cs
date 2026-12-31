// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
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

        LogSequenceNumber earliestWalLsn = LogSequenceNumber.Zero;
        IReadOnlyList<string> files = _storageDevice.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (name.StartsWith("wal_", StringComparison.Ordinal) &&
                name.EndsWith(".seg", StringComparison.Ordinal) &&
                name.Length == 28 &&
                ulong.TryParse(name.AsSpan(4, 20), NumberStyles.None, CultureInfo.InvariantCulture, out ulong segLsn))
            {
                LogSequenceNumber candidate = new(segLsn);
                if (earliestWalLsn == LogSequenceNumber.Zero || candidate < earliestWalLsn)
                {
                    earliestWalLsn = candidate;
                }
            }
        }

        LogSequenceNumber afterLsn = LogSequenceNumber.Zero;
        if (_snapshots.TryLoadLatestValidSnapshot(
            _tables.AsDictionary,
            earliestWalLsn,
            this.Options.AllowAutomaticSchemaUpgrade,
            this.Options.SchemaVersion,
            out LogSequenceNumber snapshotLsn))
        {
            afterLsn = snapshotLsn;
            _currentLsn = snapshotLsn;
            Volatile.Write(ref _currentLsnValue, snapshotLsn.Value);
        }

        _wal.ReplayFrom(
            afterLsn,
            commitLsn =>
            {
                _currentLsn = commitLsn;
                Volatile.Write(ref _currentLsnValue, commitLsn.Value);
            },
            (tableId, action, rowBytes, writerSchemaHash, writerColumns) =>
            {
                if (!_tables.TryGetValue(tableId, out ITableStorage? storage))
                {
                    throw new DatabaseSchemaMismatchException(
                        $"WAL contains operations for unregistered table 0x{tableId.Value:X8}.");
                }

                if (!storage.Schema.IsEphemeral)
                {
                    storage.ApplyWalOperation(
                        action,
                        rowBytes,
                        writerSchemaHash,
                        writerColumns,
                        this.Options.AllowAutomaticSchemaUpgrade);
                }
            },
            onPrepareBatchOperation: (tableId, action, rowBytes, writerSchemaHash, writerColumns) =>
            {
                if (!_tables.TryGetValue(tableId, out ITableStorage? storage))
                {
                    throw new DatabaseSchemaMismatchException(
                        $"WAL contains operations for unregistered table 0x{tableId.Value:X8}.");
                }

                if (!storage.Schema.IsEphemeral)
                {
                    storage.PrepareWalBatchOperation(
                        action,
                        rowBytes,
                        writerSchemaHash,
                        writerColumns,
                        this.Options.AllowAutomaticSchemaUpgrade);
                }
            },
            onCommitBatchOperation: (tableId, action, rowBytes, writerSchemaHash, writerColumns) =>
            {
                if (!_tables.TryGetValue(tableId, out ITableStorage? storage))
                {
                    throw new DatabaseSchemaMismatchException(
                        $"WAL contains operations for unregistered table 0x{tableId.Value:X8}.");
                }

                if (!storage.Schema.IsEphemeral)
                {
                    storage.CommitWalBatchOperation(
                        action,
                        rowBytes,
                        writerSchemaHash,
                        writerColumns,
                        this.Options.AllowAutomaticSchemaUpgrade);
                }
            });

        _tieredManager.EvictIfOverBudget();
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
        this.ThrowIfStateLockHeld();

        int reclaimed = 0;
        bool deletedRows = false;

        lock (_ioGate)
        {
            _stateLock.EnterWriteLock();
            try
            {
                ObjectDisposedException.ThrowIf(this.IsDisposed, this);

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
                            fileName.EndsWith(".tmp", StringComparison.Ordinal))
                        {
                            try
                            {
                                _storageDevice.DeleteFile(fileName);
                                reclaimed++;
                            }
                            catch (IOException)
                            {
                                // Active upload may hold an exclusive handle on the temp spool.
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
