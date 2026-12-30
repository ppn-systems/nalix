// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Concurrency;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Internal.Wal;
using Nalix.Database.Options;
using Nalix.Environment.Memory;

namespace Nalix.Database;

public sealed partial class DatabaseDataSource
{
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Group-commit batch rolls back RAM and WAL state and forwards any flush exception to every queued transaction node.")]
    internal void ExecutePartitionBatch(ReadOnlySpan<DatabasePartition.IPartitionWorkNode> batch)
    {
        if (batch.IsEmpty)
        {
            return;
        }

        Exception? flushFailure = null;
        Action<LogSequenceNumber, ReadOnlySpan<byte>>? observer = Volatile.Read(ref _commitObserver);
        List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads = observer is not null ? [] : null;

        lock (_ioGate)
        {
            _stateLock.EnterWriteLock();
            try
            {
                _undoLog.Clear();
                WalSavepoint walSavepoint = _wal.CaptureSavepoint();
                LogSequenceNumber workingLsn = _currentLsn;
                int committedCount = 0;

                try
                {
                    for (int i = 0; i < batch.Length; i++)
                    {
                        bool committed = batch[i].ExecuteDeferred(
                            this,
                            ref workingLsn,
                            observerPayloads,
                            out Exception? ioFailure);

                        if (ioFailure is not null)
                        {
                            flushFailure = ioFailure;
                            break;
                        }

                        if (committed)
                        {
                            committedCount++;
                        }
                    }

                    if (flushFailure is null &&
                        committedCount > 0 &&
                        this.Options.SyncMode == WalSyncMode.FlushPerCommit)
                    {
                        try
                        {
                            _wal.Flush(flushToDisk: true);
                        }
                        catch (Exception ex)
                        {
                            flushFailure = ex;
                        }
                    }

                    if (flushFailure is not null)
                    {
                        _undoLog.RollbackAll();
                        _wal.RollbackToSavepoint(walSavepoint);
                        this.ClearEphemeralTables();
                        _changeLog.Clear();
                        this.ResetTableScratch();
                        if (committedCount > 0)
                        {
                            _ = Interlocked.Add(ref _rolledBackTransactionCount, committedCount);
                        }
                    }
                    else
                    {
                        if (committedCount > 0)
                        {
                            _currentLsn = workingLsn;
                            Volatile.Write(ref _currentLsnValue, workingLsn.Value);
                            _ = Interlocked.Add(ref _committedTransactionCount, committedCount);

                            if (observer is not null && observerPayloads is not null)
                            {
                                for (int i = 0; i < observerPayloads.Count; i++)
                                {
                                    (LogSequenceNumber lsn, BufferLease payload) = observerPayloads[i];
                                    observer(lsn, payload.Span);
                                }
                            }
                        }

                        _undoLog.Clear();
                        _changeLog.Clear();
                        this.ResetTableScratch();
                    }
                }
                finally
                {
                    if (observerPayloads is not null)
                    {
                        for (int i = 0; i < observerPayloads.Count; i++)
                        {
                            observerPayloads[i].Payload.Dispose();
                        }
                    }
                }
            }
            finally
            {
                _stateLock.ExitWriteLock();
            }
        }

        for (int i = 0; i < batch.Length; i++)
        {
            if (flushFailure is not null)
            {
                batch[i].PublishFlushFailure(flushFailure);
            }
            else
            {
                batch[i].PublishCompletion();
            }
        }
    }

    internal TResult ExecuteTransactionDeferred<TState, TResult>(
        TState state,
        Func<DatabaseTransaction, TState, TResult> command,
        ref LogSequenceNumber workingLsn,
        List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
        out LogSequenceNumber committedLsn,
        out Exception? ioFailure)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        int undoSavepoint = _undoLog.Count;
        _changeLog.Clear();

        DatabaseTransaction tx = new(_tables, _undoLog, _changeLog);
        TResult result;

        try
        {
            result = command(tx, state);
        }
        catch
        {
            _undoLog.RollbackTo(undoSavepoint);
            _changeLog.Clear();
            this.ResetTableScratch();
            _ = Interlocked.Increment(ref _rolledBackTransactionCount);
            ioFailure = null;
            throw;
        }

        if (_changeLog.EffectiveCount == 0)
        {
            _changeLog.Clear();
            committedLsn = workingLsn;
            ioFailure = null;
            return result;
        }

        ReadOnlySpan<ChangeLog.ChangeRecord> records = _changeLog.Records;
        bool writeWal = this.Options.SyncMode != WalSyncMode.Disabled;
        int walOps = 0;
        int walPayloadBytes = 0;
        int obsPayloadBytes = 0;

        if (writeWal || observerPayloads is not null)
        {
            for (int i = 0; i < records.Length; i++)
            {
                ChangeLog.ChangeRecord rec = records[i];
                if (rec.Action == ChangeAction.None)
                {
                    continue;
                }

                int entryBytes = ChangeBatchFormat.EntryHeaderSize +
                                 rec.Table.GetCommittedRowSize(rec.Address, rec.DeletedSavedRowIndex);

                if (writeWal && !rec.Table.Schema.IsEphemeral)
                {
                    walOps++;
                    walPayloadBytes += entryBytes;
                }

                if (observerPayloads is not null)
                {
                    obsPayloadBytes += entryBytes;
                }
            }
        }

        LogSequenceNumber nextLsn = workingLsn.Next();
        if (writeWal && walOps > 0)
        {
            try
            {
                long tsUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                _wal.AppendCommit(nextLsn, tsUnixMs, records, walOps, walPayloadBytes, deferDiskFlush: true);
            }
            catch (Exception ex) when (ex is IOException)
            {
                ioFailure = ex;
                committedLsn = workingLsn;
                return result;
            }
        }

        if (observerPayloads is not null && obsPayloadBytes > 0)
        {
            BufferLease obsLease = BufferLease.Rent(obsPayloadBytes);
            try
            {
                DataWriter obsWriter = new(obsLease.SpanFull);
                for (int i = 0; i < records.Length; i++)
                {
                    ChangeLog.ChangeRecord rec = records[i];
                    if (rec.Action == ChangeAction.None)
                    {
                        continue;
                    }

                    int rowBytes = rec.Table.GetCommittedRowSize(rec.Address, rec.DeletedSavedRowIndex);
                    ChangeBatchFormat.WriteEntryHeader(ref obsWriter, rec.Table.Schema.Id, rec.Action, rowBytes);
                    rec.Table.WriteCommittedRow(ref obsWriter, rec.Address, rec.DeletedSavedRowIndex);
                }

                obsLease.CommitLength(obsWriter.WrittenCount);
                observerPayloads.Add((nextLsn, obsLease));
            }
            catch
            {
                obsLease.Dispose();
                throw;
            }
        }

        workingLsn = nextLsn;
        committedLsn = nextLsn;
        ioFailure = null;
        _changeLog.Clear();
        this.ClearEphemeralTables();
        return result;
    }

    private void ClearEphemeralTables()
    {
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            if (_orderedTables[i].Schema.IsEphemeral && _orderedTables[i].Count > 0)
            {
                _orderedTables[i].ClearAll();
            }
        }
    }

    private void ResetTableScratch()
    {
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            _orderedTables[i].ResetTransactionScratch();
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
            _tables,
            earliestWalLsn,
            this.Options.AllowAutomaticSchemaUpgrade,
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
                if (_tables.TryGetValue(tableId, out ITableStorage? storage) && !storage.Schema.IsEphemeral)
                {
                    storage.ApplyWalOperation(
                        action,
                        rowBytes,
                        writerSchemaHash,
                        writerColumns,
                        this.Options.AllowAutomaticSchemaUpgrade);
                }
            });
    }
}
