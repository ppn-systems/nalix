// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Concurrency;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Internal.Wal;
using Nalix.Database.Options;
using Nalix.Environment.Memory;
using Nalix.Framework.Memory.Pools;

namespace Nalix.Database;

public sealed partial class DatabaseDataSource
{
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Group-commit batch rolls back RAM and WAL state and forwards any flush exception to every queued transaction node exactly once.")]
    internal void ExecutePartitionBatch(ReadOnlySpan<DatabasePartition.IPartitionWorkNode> batch)
    {
        this.ThrowIfReadOnly();
        this.ThrowIfStateLockHeld();
        if (batch.IsEmpty)
        {
            return;
        }

        Exception? flushFailure = null;
        Exception? unexpectedFailure = null;
        bool batchSucceeded = false;
        Action<LogSequenceNumber, ReadOnlySpan<byte>>? observer = Volatile.Read(ref _commitObserver);
        List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads = observer is not null
            ? ListPool<(LogSequenceNumber Lsn, BufferLease Payload)>.Instance.Rent(batch.Length)
            : null;

        try
        {
            lock (_ioGate)
            {
                _stateLock.EnterWriteLock();
                try
                {
                    _undoLog.Clear();
                    WalSavepoint walSavepoint = _wal.CaptureSavepoint();
                    LogSequenceNumber workingLsn = _currentLsn;
                    int committedCount = 0;
                    bool hadDeferredIoFailure = false;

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
                                hadDeferredIoFailure = true;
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
                            _undoLog.RollbackAll(skipEphemeral: true);
                            try
                            {
                                _wal.RollbackToSavepoint(walSavepoint);
                            }
                            catch
                            {
                            }

                            this.DiscardStagedSubscriptionDeltas();
                            this.ClearEphemeralTables();
                            _changeLog.Clear();
                            this.ResetTableScratch();

                            int totalRolledBack = committedCount + (hadDeferredIoFailure ? 1 : 0);
                            if (totalRolledBack > 0)
                            {
                                _ = Interlocked.Add(ref _rolledBackTransactionCount, totalRolledBack);
                            }
                        }
                        else
                        {
                            if (committedCount > 0)
                            {
                                _currentLsn = workingLsn;
                                Volatile.Write(ref _currentLsnValue, workingLsn.Value);
                                _ = Interlocked.Add(ref _committedTransactionCount, committedCount);

                                if (this.Subscriptions.HasActiveSubscriptions)
                                {
                                    this.CommitStagedSubscriptionDeltas();
                                }

                                if (observer is not null && observerPayloads is not null)
                                {
                                    for (int i = 0; i < observerPayloads.Count; i++)
                                    {
                                        (LogSequenceNumber lsn, BufferLease payload) = observerPayloads[i];
                                        try
                                        {
                                            observer(lsn, payload.Span);
                                        }
                                        catch
                                        {
                                        }
                                    }
                                }
                            }

                            _undoLog.Clear();
                            _changeLog.Clear();
                            this.ResetTableScratch();
                            _tieredManager.EvictIfOverBudget();
                            batchSucceeded = true;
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

                            ListPool<(LogSequenceNumber Lsn, BufferLease Payload)>.Instance.Return(observerPayloads);
                        }
                    }
                }
                finally
                {
                    _stateLock.ExitWriteLock();
                }
            }
        }
        catch (Exception ex)
        {
            // Not rethrown: the finally below hands the failure to every node, and the partition
            // loop must not signal those nodes a second time.
            unexpectedFailure = ex;
        }
        finally
        {
            Exception? failure = flushFailure ?? unexpectedFailure;
            for (int i = 0; i < batch.Length; i++)
            {
                if (failure is not null || !batchSucceeded)
                {
                    batch[i].PublishFlushFailure(failure ?? new InvalidOperationException("Partition batch failed."));
                }
                else
                {
                    batch[i].PublishCompletion();
                }
            }
        }

        if (batchSucceeded)
        {
            try
            {
                this.Subscriptions.FlushCommittedDeltas(_orderedTables);
            }
            catch
            {
                // Every node already completed; a dispatch failure must not reach the partition loop,
                // which would signal those (possibly recycled) nodes again and stop the worker.
            }
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Deferred WAL append failures are captured into ioFailure for batch-level rollback.")]
    internal TResult ExecuteTransactionDeferred<TState, TResult>(
        TState state,
        Func<DatabaseTransaction, TState, TResult> command,
        ref LogSequenceNumber workingLsn,
        List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
        out LogSequenceNumber committedLsn,
        out Exception? ioFailure)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        _undoLog.ThrowIfFailed();

        int undoSavepoint = _undoLog.Count;
        _changeLog.Clear();

        ulong txToken = Interlocked.Increment(ref _nextTxToken);
        Volatile.Write(ref _activeTxToken, txToken);
        DatabaseTransaction tx = new(_tables, _undoLog, _changeLog, _timeProvider, this, txToken);
        TResult result;

        try
        {
            result = command(tx, state);
            _undoLog.ThrowIfFailed();
        }
        catch
        {
            _undoLog.RollbackTo(undoSavepoint);
            _changeLog.Clear();
            _ = Interlocked.Increment(ref _rolledBackTransactionCount);
            ioFailure = null;
            throw;
        }
        finally
        {
            Volatile.Write(ref _activeTxToken, 0UL);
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
        int walOps;
        int walPayloadBytes;
        LogSequenceNumber nextLsn = workingLsn.Next();

        try
        {
            MeasureCommittedChanges(
                records,
                writeWal,
                observerPayloads is not null,
                out walOps,
                out walPayloadBytes,
                out int obsPayloadBytes);

            if (this.Subscriptions.HasActiveSubscriptions)
            {
                this.StageSubscriptionDeltas(nextLsn, records);
            }

            // Last, so that a transaction failing here never reaches the observer together with the rest of the batch.
            if (observerPayloads is not null && obsPayloadBytes > 0)
            {
                BufferLease obsLease = BufferLease.Rent(obsPayloadBytes);
                try
                {
                    int written = WriteObserverBatch(records, obsLease.SpanFull);
                    obsLease.CommitLength(written);
                    observerPayloads.Add((nextLsn, obsLease));
                }
                catch
                {
                    obsLease.Dispose();
                    throw;
                }
            }
        }
        catch
        {
            _undoLog.RollbackTo(undoSavepoint);

            // Transactions before this one in the batch still commit, so only what this one staged is dropped.
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                _orderedTables[i].SubscriptionHub?.DiscardStaged(nextLsn);
            }

            _changeLog.Clear();
            _ = Interlocked.Increment(ref _rolledBackTransactionCount);
            throw;
        }

        if (writeWal && walOps > 0)
        {
            try
            {
                long tsUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                _wal.AppendCommit(nextLsn, tsUnixMs, records, walOps, walPayloadBytes, deferDiskFlush: true);
            }
            catch (Exception ex)
            {
                ioFailure = ex;
                committedLsn = workingLsn;
                return result;
            }
        }

        workingLsn = nextLsn;
        committedLsn = nextLsn;
        ioFailure = null;
        _changeLog.Clear();
        this.ClearEphemeralTables();
        return result;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Commit observer exceptions must not abort post-commit cleanup or misreport a committed transaction.")]
    internal TResult ExecuteTransactionCore<TState, TResult>(
        TState state,
        Func<DatabaseTransaction, TState, TResult> command,
        bool deferDiskFlush,
        out LogSequenceNumber committedLsn)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        _undoLog.ThrowIfFailed();

        _undoLog.Clear();
        _changeLog.Clear();

        ulong txToken = Interlocked.Increment(ref _nextTxToken);
        Volatile.Write(ref _activeTxToken, txToken);
        DatabaseTransaction tx = new(_tables, _undoLog, _changeLog, _timeProvider, this, txToken);
        TResult result;

        try
        {
            result = command(tx, state);
            _undoLog.ThrowIfFailed();
        }
        catch
        {
            _undoLog.RollbackAll();
            _changeLog.Clear();
            this.ResetTableScratch();
            _tieredManager.EvictIfOverBudget();
            _ = Interlocked.Increment(ref _rolledBackTransactionCount);
            throw;
        }
        finally
        {
            Volatile.Write(ref _activeTxToken, 0UL);
        }

        if (_changeLog.EffectiveCount == 0)
        {
            bool hasUndo = _undoLog.Count > 0;
            _undoLog.Clear();
            _changeLog.Clear();
            if (hasUndo)
            {
                this.ResetTableScratch();
            }

            _tieredManager.EvictIfOverBudget();
            committedLsn = _currentLsn;
            return result;
        }

        ReadOnlySpan<ChangeLog.ChangeRecord> records = _changeLog.Records;
        Action<LogSequenceNumber, ReadOnlySpan<byte>>? observer = Volatile.Read(ref _commitObserver);
        bool writeWal = this.Options.SyncMode != WalSyncMode.Disabled;
        LogSequenceNumber nextLsn = _currentLsn.Next();
        int obsPayloadBytes;
        bool stageDeltas = this.Subscriptions.HasActiveSubscriptions;
        WalSavepoint? walSavepoint = null;
        try
        {
            // Measuring and staging read the changed rows, and a page evicted during the transaction comes back from the swap file
            // for that, so both can fail and must happen before the commit is in the log, inside the rollback scope.
            MeasureCommittedChanges(
                records,
                writeWal,
                observer is not null,
                out int walOps,
                out int walPayloadBytes,
                out obsPayloadBytes);

            if (stageDeltas)
            {
                this.StageSubscriptionDeltas(nextLsn, records);
            }

            if (writeWal && walOps > 0)
            {
                // CaptureSavepoint writes the buffer left by earlier Buffered commits and can fail. A failed write leaves those
                // earlier bytes pending in the buffer (they are retried by the next flush), so there is no WAL position to restore
                // and only this transaction's in-memory effects are undone.
                walSavepoint = _wal.CaptureSavepoint();
                long tsUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                _wal.AppendCommit(nextLsn, tsUnixMs, records, walOps, walPayloadBytes, deferDiskFlush);
            }
        }
        catch
        {
            _undoLog.RollbackAll();
            if (walSavepoint is not null)
            {
                try
                {
                    _wal.RollbackToSavepoint(walSavepoint.Value);
                }
                catch
                {
                }
            }

            this.DiscardStagedSubscriptionDeltas();
            _changeLog.Clear();
            this.ResetTableScratch();
            _ = Interlocked.Increment(ref _rolledBackTransactionCount);
            throw;
        }

        _currentLsn = nextLsn;
        Volatile.Write(ref _currentLsnValue, nextLsn.Value);
        committedLsn = nextLsn;
        _ = Interlocked.Increment(ref _committedTransactionCount);

        if (stageDeltas)
        {
            this.CommitStagedSubscriptionDeltas();
        }

        if (observer is not null && obsPayloadBytes > 0)
        {
            byte[] obsBuffer = BufferLease.ByteArrayPool.Rent(obsPayloadBytes);
            try
            {
                int written = WriteObserverBatch(records, obsBuffer.AsSpan(0, obsPayloadBytes));
                observer(nextLsn, obsBuffer.AsSpan(0, written));
            }
            catch
            {
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(obsBuffer);
            }
        }

        bool shouldResetScratch = _undoLog.Count > 0;
        _undoLog.Clear();
        _changeLog.Clear();
        if (shouldResetScratch)
        {
            this.ResetTableScratch();
        }

        this.ClearEphemeralTables();
        _tieredManager.EvictIfOverBudget();

        return result;
    }

    private static void MeasureCommittedChanges(
        ReadOnlySpan<ChangeLog.ChangeRecord> records,
        bool writeWal,
        bool collectObserver,
        out int walOps,
        out int walPayloadBytes,
        out int obsPayloadBytes)
    {
        walOps = 0;
        walPayloadBytes = 0;
        obsPayloadBytes = 0;

        if (!writeWal && !collectObserver)
        {
            return;
        }

        for (int i = 0; i < records.Length; i++)
        {
            ChangeLog.ChangeRecord rec = records[i];
            if (rec.Action == ChangeAction.None)
            {
                continue;
            }

            int entryBytes = ChangeBatchFormat.EntryHeaderSize +
                             rec.Table.GetCommittedRowSize(
                                 rec.Address,
                                 rec.Action == ChangeAction.Delete ? rec.SavedRowIndex : -1);

            if (writeWal && !rec.Table.Schema.IsEphemeral)
            {
                walOps++;
                walPayloadBytes += entryBytes;
            }

            if (collectObserver)
            {
                obsPayloadBytes += entryBytes;
            }
        }
    }

    private static int WriteObserverBatch(ReadOnlySpan<ChangeLog.ChangeRecord> records, Span<byte> destination)
    {
        DataWriter obsWriter = new(destination);
        for (int i = 0; i < records.Length; i++)
        {
            ChangeLog.ChangeRecord rec = records[i];
            if (rec.Action == ChangeAction.None)
            {
                continue;
            }

            int headerOffset = obsWriter.WrittenCount;
            obsWriter.Expand(ChangeBatchFormat.EntryHeaderSize);
            obsWriter.Advance(ChangeBatchFormat.EntryHeaderSize);
            int rowStart = obsWriter.WrittenCount;
            rec.Table.WriteCommittedRow(
                ref obsWriter,
                rec.Address,
                rec.Action == ChangeAction.Delete ? rec.SavedRowIndex : -1);
            int rowBytes = obsWriter.WrittenCount - rowStart;
            ChangeBatchFormat.WriteEntryHeaderAt(
                destination.Slice(headerOffset, ChangeBatchFormat.EntryHeaderSize),
                rec.Table.Schema.Id,
                rec.Action,
                rowBytes);
        }

        return obsWriter.WrittenCount;
    }

    private void ClearEphemeralTables()
    {
        for (int i = 0; i < _ephemeralTables.Length; i++)
        {
            if (_ephemeralTables[i].Count > 0)
            {
                _ephemeralTables[i].ClearAll();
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

    private void StageSubscriptionDeltas(LogSequenceNumber lsn, ReadOnlySpan<ChangeLog.ChangeRecord> records)
    {
        for (int i = 0; i < records.Length; i++)
        {
            ChangeLog.ChangeRecord rec = records[i];
            if (rec.Action == ChangeAction.None)
            {
                continue;
            }

            rec.Table.SubscriptionHub?.StageRecord(lsn, rec.Action, rec.Address, rec.SavedRowIndex);
        }
    }

    private void CommitStagedSubscriptionDeltas()
    {
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            _orderedTables[i].SubscriptionHub?.CommitStaged();
        }
    }

    private void DiscardStagedSubscriptionDeltas()
    {
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            _orderedTables[i].SubscriptionHub?.DiscardStaged();
        }
    }
}
