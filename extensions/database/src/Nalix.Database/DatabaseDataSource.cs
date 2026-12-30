// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Internal.Wal;
using Nalix.Database.Options;
using Nalix.Environment.Memory;

namespace Nalix.Database;

/// <summary>
/// Represents a configured, thread-safe, Native-AOT in-memory database engine instance managing typed slabs,
/// zero-boxing secondary indexes, undoable transactions, snapshots, and Write-Ahead Log (WAL) durability.
/// </summary>
public sealed class DatabaseDataSource : IReportable, IDisposable, IAsyncDisposable
{
    private readonly Lock _writeGate = new();
    private readonly IStorageDevice _storageDevice;
    private readonly bool _ownsStorageDevice;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<TableId, ITableStorage> _tables;
    private readonly ITableStorage[] _orderedTables;
    private readonly WriteAheadLog _wal;
    private readonly SnapshotStore _snapshots;
    private readonly UndoLog _undoLog = new();
    private readonly ChangeLog _changeLog = new();
    private Action<LogSequenceNumber, ReadOnlySpan<byte>>? _commitObserver;
    private LogSequenceNumber _currentLsn;
    private long _committedTransactionCount;
    private long _rolledBackTransactionCount;
    private int _disposed;

    /// <summary>
    /// Gets the validated configuration options for this data source.
    /// </summary>
    public DatabaseOptions Options { get; }

    /// <summary>
    /// Gets the most recently committed <see cref="LogSequenceNumber"/>.
    /// </summary>
    public LogSequenceNumber CurrentLsn
    {
        get
        {
            lock (_writeGate)
            {
                return _currentLsn;
            }
        }
    }

    /// <summary>
    /// Gets the total number of committed write transactions observed by this instance.
    /// </summary>
    public long CommittedTransactionCount => Volatile.Read(ref _committedTransactionCount);

    /// <summary>
    /// Gets the total number of rolled-back write transactions observed by this instance.
    /// </summary>
    public long RolledBackTransactionCount => Volatile.Read(ref _rolledBackTransactionCount);

    /// <summary>
    /// Gets a value indicating whether this data source has been disposed.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal DatabaseDataSource(
        DatabaseOptions options,
        IStorageDevice storageDevice,
        bool ownsStorageDevice,
        TimeProvider timeProvider,
        IReadOnlyList<Func<ushort, int, ITableStorage>> tableFactories)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(storageDevice);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(tableFactories);

        this.Options = options;
        _storageDevice = storageDevice;
        _ownsStorageDevice = ownsStorageDevice;
        _timeProvider = timeProvider;
        _tables = new Dictionary<TableId, ITableStorage>(tableFactories.Count);
        _orderedTables = new ITableStorage[tableFactories.Count];

        for (int i = 0; i < tableFactories.Count; i++)
        {
            ITableStorage storage = tableFactories[i]((ushort)i, options.PageSlotCapacity);
            _tables.Add(storage.Schema.Id, storage);
            _orderedTables[i] = storage;
        }

        _snapshots = new SnapshotStore(_storageDevice);
        _wal = new WriteAheadLog(_storageDevice, options.MaxWalSegmentBytes, options.WalBufferBytes, options.SyncMode);

        this.RecoverState();
    }

    /// <summary>
    /// Registers or clears a post-commit binary observer receiving committed LSN and <see cref="ChangeBatchFormat"/> encoded change bytes.
    /// </summary>
    /// <param name="observer">The observer callback, or <see langword="null"/> to detach.</param>
    public void SetCommitObserver(Action<LogSequenceNumber, ReadOnlySpan<byte>>? observer)
        => Volatile.Write(ref _commitObserver, observer);

    /// <summary>
    /// Exports all committed rows of <paramref name="tableId"/> into a pooled <see cref="BufferLease"/>
    /// formatted via <see cref="ChangeBatchFormat.WriteSnapshotRowHeader"/>.
    /// </summary>
    /// <param name="tableId">The target table identifier.</param>
    /// <param name="snapshotLsn">Receives the consistent <see cref="LogSequenceNumber"/> of the snapshot.</param>
    /// <param name="rowCount">Receives the number of serialized rows.</param>
    /// <returns>An owned <see cref="BufferLease"/> containing the encoded snapshot rows (caller must dispose).</returns>
    public BufferLease ExportTableSnapshotLease(
        TableId tableId,
        out LogSequenceNumber snapshotLsn,
        out uint rowCount)
    {
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);

            if (!_tables.TryGetValue(tableId, out ITableStorage? storage))
            {
                throw new KeyNotFoundException($"TableId {tableId} is not registered.");
            }

            int payloadSize = storage.GetSnapshotPayloadSize(out int count);
            snapshotLsn = _currentLsn;
            rowCount = (uint)count;

            if (payloadSize == 0)
            {
                return BufferLease.Rent(0);
            }

            BufferLease lease = BufferLease.Rent(payloadSize);
            try
            {
                DataWriter writer = new(lease.SpanFull);
                storage.WriteSnapshotRows(ref writer);
                lease.CommitLength(writer.WrittenCount);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Executes an atomic write transaction and returns the committed <see cref="LogSequenceNumber"/>.
    /// </summary>
    /// <param name="command">The transactional command callback.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/> (or current LSN when no rows changed).</returns>
    public LogSequenceNumber ExecuteTransaction(Action<DatabaseTransaction> command)
    {
        ArgumentNullException.ThrowIfNull(command);

        _ = this.ExecuteTransaction(command, static (tx, cmd) =>
        {
            cmd(tx);
            return 0;
        }, out LogSequenceNumber lsn);

        return lsn;
    }

    /// <summary>
    /// Executes an atomic write transaction with caller-supplied state and zero closure allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="command"/>.</param>
    /// <param name="command">The transactional command callback.</param>
    /// <returns>The committed <see cref="LogSequenceNumber"/> (or current LSN when no rows changed).</returns>
    public LogSequenceNumber ExecuteTransaction<TState>(
        TState state,
        Action<DatabaseTransaction, TState> command)
    {
        ArgumentNullException.ThrowIfNull(command);

        _ = this.ExecuteTransaction((state, command), static (tx, s) =>
        {
            s.command(tx, s.state);
            return 0;
        }, out LogSequenceNumber lsn);

        return lsn;
    }

    /// <summary>
    /// Executes an atomic write transaction returning both a result value and the committed <see cref="LogSequenceNumber"/>.
    /// </summary>
    /// <typeparam name="TResult">The result type produced by <paramref name="command"/>.</typeparam>
    /// <param name="command">The transactional command callback.</param>
    /// <param name="committedLsn">Receives the committed <see cref="LogSequenceNumber"/>.</param>
    /// <returns>The value returned by <paramref name="command"/>.</returns>
    public TResult ExecuteTransaction<TResult>(
        Func<DatabaseTransaction, TResult> command,
        out LogSequenceNumber committedLsn)
    {
        ArgumentNullException.ThrowIfNull(command);
        return this.ExecuteTransaction(command, static (tx, cmd) => cmd(tx), out committedLsn);
    }

    /// <summary>
    /// Executes an atomic write transaction with caller-supplied state, returning both a result and the committed LSN.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type produced by <paramref name="command"/>.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="command"/>.</param>
    /// <param name="command">The transactional command callback.</param>
    /// <param name="committedLsn">Receives the committed <see cref="LogSequenceNumber"/>.</param>
    /// <returns>The value returned by <paramref name="command"/>.</returns>
    public TResult ExecuteTransaction<TState, TResult>(
        TState state,
        Func<DatabaseTransaction, TState, TResult> command,
        out LogSequenceNumber committedLsn)
    {
        ArgumentNullException.ThrowIfNull(command);

        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);

            _undoLog.Clear();
            _changeLog.Clear();

            DatabaseTransaction tx = new(_tables, _undoLog, _changeLog);
            TResult result;

            try
            {
                result = command(tx, state);
            }
            catch
            {
                _undoLog.RollbackAll();
                _changeLog.Clear();
                this.ResetTableScratch();
                _ = Interlocked.Increment(ref _rolledBackTransactionCount);
                throw;
            }

            if (_changeLog.EffectiveCount == 0)
            {
                _undoLog.Clear();
                _changeLog.Clear();
                this.ResetTableScratch();
                committedLsn = _currentLsn;
                return result;
            }

            ReadOnlySpan<ChangeLog.ChangeRecord> records = _changeLog.Records;
            Action<LogSequenceNumber, ReadOnlySpan<byte>>? observer = Volatile.Read(ref _commitObserver);
            int walOps = 0;
            int walPayloadBytes = 0;
            int obsPayloadBytes = 0;

            for (int i = 0; i < records.Length; i++)
            {
                ChangeLog.ChangeRecord rec = records[i];
                if (rec.Action == ChangeAction.None)
                {
                    continue;
                }

                int entryBytes = ChangeBatchFormat.EntryHeaderSize +
                                 rec.Table.GetCommittedRowSize(rec.Address, rec.DeletedSavedRowIndex);

                if (!rec.Table.Schema.IsEphemeral)
                {
                    walOps++;
                    walPayloadBytes += entryBytes;
                }

                if (observer is not null)
                {
                    obsPayloadBytes += entryBytes;
                }
            }

            LogSequenceNumber nextLsn = _currentLsn.Next();
            if (walOps > 0)
            {
                try
                {
                    long tsUnixMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                    _wal.AppendCommit(nextLsn, tsUnixMs, records, walOps, walPayloadBytes);
                }
                catch
                {
                    _undoLog.RollbackAll();
                    _changeLog.Clear();
                    this.ResetTableScratch();
                    _ = Interlocked.Increment(ref _rolledBackTransactionCount);
                    throw;
                }
            }

            _currentLsn = nextLsn;
            committedLsn = nextLsn;
            _ = Interlocked.Increment(ref _committedTransactionCount);

            if (observer is not null && obsPayloadBytes > 0)
            {
                byte[] obsBuffer = BufferLease.ByteArrayPool.Rent(obsPayloadBytes);
                try
                {
                    DataWriter obsWriter = new(obsBuffer.AsSpan(0, obsPayloadBytes));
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

                    observer(nextLsn, obsBuffer.AsSpan(0, obsWriter.WrittenCount));
                }
                finally
                {
                    BufferLease.ByteArrayPool.Return(obsBuffer);
                }
            }

            _undoLog.Clear();
            _changeLog.Clear();
            this.ResetTableScratch();

            for (int i = 0; i < _orderedTables.Length; i++)
            {
                if (_orderedTables[i].Schema.IsEphemeral && _orderedTables[i].Count > 0)
                {
                    _orderedTables[i].ClearAll();
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Executes a read-only point-in-time query against the current committed state.
    /// </summary>
    /// <param name="reader">The read callback.</param>
    public void Read(Action<ReadOnlySnapshot> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            reader(new ReadOnlySnapshot(_tables));
        }
    }

    /// <summary>
    /// Executes a read-only point-in-time query returning a value.
    /// </summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TResult>(Func<ReadOnlySnapshot, TResult> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            return reader(new ReadOnlySnapshot(_tables));
        }
    }

    /// <summary>
    /// Executes a read-only point-in-time query with caller state and zero closure allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="reader"/>.</param>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TState, TResult>(TState state, Func<ReadOnlySnapshot, TState, TResult> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            return reader(new ReadOnlySnapshot(_tables), state);
        }
    }

    /// <summary>
    /// Flushes any buffered Write-Ahead Log (WAL) frames to the underlying storage device.
    /// </summary>
    public void FlushWal()
    {
        lock (_writeGate)
        {
            if (this.IsDisposed)
            {
                return;
            }

            _wal.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Captures a point-in-time snapshot at <see cref="CurrentLsn"/> and optionally prunes older WAL segments.
    /// </summary>
    /// <param name="pruneWalSegments">Whether to delete closed WAL segments superseded by this snapshot.</param>
    /// <returns>The <see cref="LogSequenceNumber"/> captured by the snapshot.</returns>
    public LogSequenceNumber CreateSnapshot(bool pruneWalSegments = true)
    {
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);

            _wal.Flush(flushToDisk: true);
            _snapshots.CreateSnapshot(_currentLsn, _orderedTables);
            if (pruneWalSegments)
            {
                _ = _wal.PruneSegmentsBefore(_currentLsn);
            }

            return _currentLsn;
        }
    }

    /// <inheritdoc/>
    public string GenerateReport()
    {
        lock (_writeGate)
        {
            long totalRows = 0L;
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                totalRows += _orderedTables[i].Count;
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "DatabaseDataSource: lsn={0}, tables={1}, rows={2}, commits={3}, rollbacks={4}, walBuffered={5}B, sync={6}",
                _currentLsn.Value,
                _orderedTables.Length,
                totalRows,
                Volatile.Read(ref _committedTransactionCount),
                Volatile.Read(ref _rolledBackTransactionCount),
                _wal.BufferedBytes,
                this.Options.SyncMode);
        }
    }

    /// <inheritdoc/>
    public void WriteReportData(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        lock (_writeGate)
        {
            long totalRows = 0L;
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                totalRows += _orderedTables[i].Count;
            }

            writer.WriteStartObject();
            writer.WriteNumber("currentLsn", _currentLsn.Value);
            writer.WriteNumber("tableCount", _orderedTables.Length);
            writer.WriteNumber("totalRows", totalRows);
            writer.WriteNumber("committedTransactions", Volatile.Read(ref _committedTransactionCount));
            writer.WriteNumber("rolledBackTransactions", Volatile.Read(ref _rolledBackTransactionCount));
            writer.WriteNumber("walBufferedBytes", _wal.BufferedBytes);
            writer.WriteString("syncMode", this.Options.SyncMode.ToString());
            writer.WriteEndObject();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_writeGate)
        {
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                _orderedTables[i].Dispose();
            }

            _tables.Clear();
            _wal.Dispose();
            if (_ownsStorageDevice)
            {
                _storageDevice.Dispose();
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        this.Dispose();
        return ValueTask.CompletedTask;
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
        LogSequenceNumber afterLsn = LogSequenceNumber.Zero;
        if (_snapshots.TryLoadLatestValidSnapshot(_tables, out LogSequenceNumber snapshotLsn))
        {
            afterLsn = snapshotLsn;
            _currentLsn = snapshotLsn;
        }

        _wal.ReplayFrom(
            afterLsn,
            commitLsn => _currentLsn = commitLsn,
            (tableId, action, rowBytes) =>
            {
                if (_tables.TryGetValue(tableId, out ITableStorage? storage) && !storage.Schema.IsEphemeral)
                {
                    storage.ApplyWalOperation(action, rowBytes);
                }
            });
    }
}
