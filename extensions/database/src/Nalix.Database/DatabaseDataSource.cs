// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Contracts.Replication;
using Nalix.Database.Memory;
using Nalix.Database.Options;
using Nalix.Database.Snapshots;
using Nalix.Database.Tables;
using Nalix.Database.Transactions;
using Nalix.Database.Wal;

namespace Nalix.Database;

/// <summary>
/// Represents a configured, thread-safe in-memory database engine instance managing pages, indexes,
/// undoable transactions, snapshots, and Write-Ahead Log (WAL) durability.
/// </summary>
public sealed class DatabaseDataSource : IDisposable, IAsyncDisposable
{
    private readonly Lock _writeGate = new();
    private readonly PagePool _pagePool;
    private readonly IStorageDevice _storageDevice;
    private readonly bool _ownsStorageDevice;
    private readonly IDatabaseClock _clock;
    private readonly IDatabaseRandom _random;
    private readonly Dictionary<TableId, ITableContainer> _tables;
    private readonly WriteAheadLog _wal;
    private readonly SnapshotRepository _snapshots;
    private readonly UndoBuffer _undoBuffer = new();
    private readonly ChangeTracker _changeTracker = new();
    private Action<LogSequenceNumber, IReadOnlyList<ChangeSetEntry>>? _commitObserver;
    private LogSequenceNumber _currentLsn;
    private int _disposed;

    internal IDatabaseRandom Random => _random;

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
    /// Gets a value indicating whether this data source has been disposed.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal DatabaseDataSource(
        DatabaseOptions options,
        IStorageDevice storageDevice,
        bool ownsStorageDevice,
        IDatabaseClock clock,
        IDatabaseRandom random,
        IReadOnlyList<Func<PagePool, ITableContainer>> tableFactories)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(storageDevice);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(tableFactories);

        this.Options = options;
        _storageDevice = storageDevice;
        _ownsStorageDevice = ownsStorageDevice;
        _clock = clock;
        _random = random;
        _pagePool = new PagePool(options.PageSizeBytes);
        _tables = new Dictionary<TableId, ITableContainer>(tableFactories.Count);

        for (int i = 0; i < tableFactories.Count; i++)
        {
            ITableContainer container = tableFactories[i](_pagePool);
            _tables.Add(container.Schema.Id, container);
        }

        _snapshots = new SnapshotRepository(_storageDevice);
        _wal = new WriteAheadLog(_storageDevice, options.MaxWalSegmentBytes);

        this.RECOVER_STATE();
    }

    /// <summary>
    /// Registers or clears the post-commit replication observer callback.
    /// </summary>
    /// <param name="observer">The callback invoked after each committed write transaction, or <see langword="null"/> to detach.</param>
    public void SetCommitObserver(Action<LogSequenceNumber, IReadOnlyList<ChangeSetEntry>>? observer)
        => Volatile.Write(ref _commitObserver, observer);

    /// <summary>
    /// Exports all committed rows of <paramref name="tableId"/> as snapshot insert entries.
    /// </summary>
    /// <param name="tableId">The target table identifier.</param>
    /// <returns>A list of encoded insert entries representing the current table contents.</returns>
    public IReadOnlyList<ChangeSetEntry> ExportTableSnapshotEntries(TableId tableId)
    {
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);

            if (!_tables.TryGetValue(tableId, out ITableContainer? container))
            {
                throw new KeyNotFoundException($"TableId {tableId} is not registered.");
            }

            List<byte[]> rows = [];
            container.ExportSnapshotRows(rows);
            ChangeSetEntry[] entries = new ChangeSetEntry[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                entries[i] = new ChangeSetEntry(tableId, ReplicationAction.Insert, rows[i]);
            }

            return entries;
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

        _ = this.ExecuteTransaction(tx =>
        {
            command(tx);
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
    public TResult ExecuteTransaction<TResult>(Func<DatabaseTransaction, TResult> command, out LogSequenceNumber committedLsn)
    {
        ArgumentNullException.ThrowIfNull(command);
        return this.ExecuteTransaction(command, static (tx, cmd) => cmd(tx), out committedLsn);
    }

    /// <summary>
    /// Executes an atomic write transaction with caller-supplied state, avoiding closure allocations on hot paths.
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

            _undoBuffer.Clear();
            _changeTracker.Clear();

            DatabaseTransaction tx = new(_tables, _undoBuffer, _changeTracker);
            TResult result;

            try
            {
                result = command(tx, state);
            }
            catch
            {
                _undoBuffer.RollbackAll();
                _changeTracker.Clear();
                throw;
            }

            IReadOnlyList<ChangeTracker.TrackedChange> tracked = _changeTracker.GetEffectiveChanges();
            if (tracked.Count == 0)
            {
                _undoBuffer.Clear();
                _changeTracker.Clear();
                committedLsn = _currentLsn;
                return result;
            }

            List<ChangeSetEntry> walEntries = new(tracked.Count);
            List<ChangeSetEntry> replicationEntries = new(tracked.Count);

            for (int i = 0; i < tracked.Count; i++)
            {
                ChangeTracker.TrackedChange change = tracked[i];
                byte[] wireBytes = change.Action == ReplicationAction.Delete
                    ? change.DeletedWireBytes!
                    : change.Table.SerializeRowWire(change.Address);

                ChangeSetEntry entry = new(change.Table.Schema.Id, change.Action, wireBytes);
                replicationEntries.Add(entry);

                if (!change.Table.Schema.IsEphemeral)
                {
                    walEntries.Add(entry);
                }
            }

            LogSequenceNumber nextLsn = _currentLsn.Next();
            if (walEntries.Count > 0)
            {
                try
                {
                    _wal.AppendCommit(nextLsn, _clock.UtcNowUnixMilliseconds, walEntries);
                }
                catch
                {
                    _undoBuffer.RollbackAll();
                    _changeTracker.Clear();
                    throw;
                }
            }

            _currentLsn = nextLsn;
            committedLsn = nextLsn;

            _undoBuffer.Clear();
            _changeTracker.Clear();

            // Clear ephemeral event tables after extracting change batch so transient rows never accumulate.
            foreach (ITableContainer container in _tables.Values)
            {
                if (container.Schema.IsEphemeral && container.Count > 0)
                {
                    container.ClearAll();
                }
            }

            Action<LogSequenceNumber, IReadOnlyList<ChangeSetEntry>>? observer = Volatile.Read(ref _commitObserver);
            observer?.Invoke(nextLsn, replicationEntries);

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
    /// Captures a point-in-time snapshot at <see cref="CurrentLsn"/> and optionally prunes older WAL segments.
    /// </summary>
    /// <param name="pruneWalSegments">Whether to delete closed WAL segments superseded by this snapshot.</param>
    /// <returns>The <see cref="LogSequenceNumber"/> captured by the snapshot.</returns>
    public LogSequenceNumber CreateSnapshot(bool pruneWalSegments = true)
    {
        lock (_writeGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);

            _snapshots.CreateSnapshot(_currentLsn, _tables.Values);
            if (pruneWalSegments)
            {
                _ = _wal.PruneSegmentsBefore(_currentLsn);
            }

            return _currentLsn;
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
            foreach (ITableContainer container in _tables.Values)
            {
                container.Dispose();
            }

            _tables.Clear();
            _wal.Dispose();
            _pagePool.Dispose();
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

    private void RECOVER_STATE()
    {
        LogSequenceNumber afterLsn = LogSequenceNumber.Zero;
        if (_snapshots.TryLoadLatestValidSnapshot(_tables, out LogSequenceNumber snapshotLsn))
        {
            afterLsn = snapshotLsn;
            _currentLsn = snapshotLsn;
        }

        _wal.ReplayFrom(afterLsn, commit =>
        {
            for (int i = 0; i < commit.Operations.Count; i++)
            {
                WalOperation op = commit.Operations[i];
                if (_tables.TryGetValue(op.TableId, out ITableContainer? container) && !container.Schema.IsEphemeral)
                {
                    container.ApplyWalOperation(op.Action, op.RowWireBytes);
                }
            }

            _currentLsn = commit.Lsn;
        });
    }
}
