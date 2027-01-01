// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nalix.Abstractions;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Files;
using Nalix.Database.Internal.Locking;
using Nalix.Database.Internal.Migrations;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Security;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Internal.Wal;
using Nalix.Database.Migrations;
using Nalix.Database.Options;
using Nalix.Database.Scheduling;
using Nalix.Database.Storage;
using Nalix.Database.Subscriptions;
using Nalix.Environment.Memory;

namespace Nalix.Database;

/// <summary>
/// Represents a configured, thread-safe, Native-AOT in-memory database engine instance managing typed slabs,
/// zero-boxing secondary/ordered indexes, concurrent readers, group-committed WAL durability, and streaming snapshots.
/// </summary>
public sealed partial class DatabaseDataSource : IReportable, IDisposable, IAsyncDisposable
{
    private readonly Lock _ioGate = new();
    private readonly ReaderWriterLockSlim _stateLock = new(LockRecursionPolicy.NoRecursion);
    private readonly IStorageDevice _storageDevice;
    private readonly IDisposable? _directoryLock;
    private readonly bool _ownsStorageDevice;
    private readonly TimeProvider _timeProvider;
    private readonly TableDirectory _tables;
    private readonly ITableStorage[] _orderedTables;
    private readonly ITableStorage[] _ephemeralTables;
    private readonly DatabaseMigrator _migrator;
    private readonly WriteAheadLog _wal;
    private readonly RescueRecorder? _rescue;
    private readonly SnapshotStore _snapshots;
    private readonly TieredStorageManager _tieredManager;
    private readonly UndoLog _undoLog = new();
    private readonly ChangeLog _changeLog = new();
    private Action<LogSequenceNumber, ReadOnlySpan<byte>>? _commitObserver;
    private LogSequenceNumber _currentLsn;
    private ulong _currentLsnValue;
    private ulong _nextTxToken;
    private ulong _activeTxToken;
    private long _committedTransactionCount;
    private long _rolledBackTransactionCount;
    private bool _initialized;
    private TimeSpan _openTotalTime;
    private TimeSpan _openSnapshotLoadTime;
    private TimeSpan _openWalReplayTime;
    private TimeSpan _openTieredEvictTime;
    private int _disposed;

    internal Lock IoGate => _ioGate;

    internal bool IsReadLockHeld => _stateLock.IsReadLockHeld;

    internal bool IsWriteLockHeld => _stateLock.IsWriteLockHeld;

    internal bool IsAnyStateLockHeld => _stateLock.IsReadLockHeld || _stateLock.IsWriteLockHeld;

    internal ulong ActiveTxToken => Volatile.Read(ref _activeTxToken);

    /// <summary>
    /// Gets the validated configuration options for this data source.
    /// </summary>
    public DatabaseOptions Options { get; }

    /// <summary>
    /// Gets the most recently committed <see cref="LogSequenceNumber"/>.
    /// </summary>
    public LogSequenceNumber CurrentLsn => new(Volatile.Read(ref _currentLsnValue));

    /// <summary>
    /// Gets the total number of committed write transactions observed by this instance.
    /// </summary>
    public long CommittedTransactionCount => Volatile.Read(ref _committedTransactionCount);

    /// <summary>
    /// Gets the total number of rolled-back write transactions observed by this instance.
    /// </summary>
    public long RolledBackTransactionCount => Volatile.Read(ref _rolledBackTransactionCount);

    /// <summary>
    /// Gets the content-addressed external file store (<see cref="DatabaseFileStore"/>) bound to this data source.
    /// </summary>
    public DatabaseFileStore Files { get; }

    /// <summary>
    /// Gets the durable database-backed job scheduler (<see cref="DatabaseScheduler"/>) bound to this data source.
    /// </summary>
    public DatabaseScheduler Scheduler { get; }

    /// <summary>
    /// Gets the incremental table subscription manager (<see cref="DatabaseSubscriptionManager"/>) bound to this data source.
    /// </summary>
    public DatabaseSubscriptionManager Subscriptions { get; }

    /// <summary>
    /// Gets the approximate RAM in bytes currently held by resident <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> data pages.
    /// </summary>
    public long TieredResidentBytes => _tieredManager.ResidentBytes;

    /// <summary>
    /// Gets an estimate of the RAM in bytes held by the primary key maps and secondary indexes of all tables.
    /// </summary>
    /// <remarks>
    /// For checkpointed <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> tables with generated key codecs,
    /// primary and secondary indexes are backed by on-disk leaf blocks whose cached leaves are bounded by
    /// <see cref="Options.DatabaseOptions.TieredMemoryBudgetBytes"/>; only the compact upper-level directory, cached leaf
    /// blocks, and uncheckpointed mutation overlays reside in RAM. Non-Tiered tables keep their indexes fully resident.
    /// The value is a model-based estimate rather than an exact measurement. Reading it takes the shared state lock unless
    /// the calling thread already holds it (for example inside a transaction callback).
    /// </remarks>
    public long IndexResidentBytes
    {
        get
        {
            bool enter = !_stateLock.IsReadLockHeld && !_stateLock.IsWriteLockHeld;
            if (enter)
            {
                _stateLock.EnterReadLock();
            }

            try
            {
                return this.EstimateIndexResidentBytesCore();
            }
            finally
            {
                if (enter)
                {
                    _stateLock.ExitReadLock();
                }
            }
        }
    }

    /// <summary>
    /// Gets the number of cold <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> data pages currently evicted to disk.
    /// </summary>
    public int EvictedPageCount => _tieredManager.EvictedPageCount;

    /// <summary>
    /// Gets the pages of <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> tables that are known to be damaged.
    /// </summary>
    /// <remarks>
    /// A page is noticed when it is first read, which with <see cref="DatabaseOptions.VerifyTieredPagesOnOpen"/> set to
    /// <see langword="false"/> can be long after the open. It stays listed, also after a restart, until a checkpoint succeeds.
    /// None can succeed while a page is damaged, so the log grows: call <see cref="DropDamagedPages"/>.
    /// <see cref="VerifyTieredIntegrity"/> reads every page and so completes the list.
    /// </remarks>
    public IReadOnlyList<DatabaseDamagedPage> DamagedPages => _tieredManager.DamagedPages.ToList();

    /// <summary>
    /// Gets a value indicating whether encryption-at-rest (<see cref="CipherStorageDevice"/>) is active for this data source.
    /// </summary>
    public bool IsEncrypted => _storageDevice is CipherStorageDevice;

    /// <summary>
    /// Gets a value indicating whether this data source is a read-only view produced by 
    /// <see cref="DatabaseDataSourceBuilder.OpenRescue()"/>. Writes, snapshots and checkpoints are rejected.
    /// </summary>
    public bool IsReadOnly => _rescue is not null;

    /// <summary>
    /// Gets a value indicating whether this data source has been disposed.
    /// </summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    internal DatabaseDataSource(
        DatabaseOptions options,
        IStorageDevice storageDevice,
        bool ownsStorageDevice,
        TimeProvider timeProvider,
        IReadOnlyList<Func<ushort, int, ITableStorage>> tableFactories,
        IReadOnlyList<IDatabaseMigration>? migrations = null,
        bool deferInitialization = false,
        IDisposable? preAcquiredDirectoryLock = null,
        RescueRecorder? rescue = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(storageDevice);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(tableFactories);

        this.Options = options;
        _rescue = rescue;
        _storageDevice = storageDevice;
        _ownsStorageDevice = ownsStorageDevice;
        _timeProvider = timeProvider;
        _orderedTables = new ITableStorage[tableFactories.Count];
        _migrator = new DatabaseMigrator(this, timeProvider, migrations ?? []);

        int ephemeralCount = 0;
        for (int i = 0; i < tableFactories.Count; i++)
        {
            ITableStorage storage = tableFactories[i]((ushort)i, options.PageSlotCapacity);
            _orderedTables[i] = storage;
            if (storage.Schema.IsEphemeral)
            {
                ephemeralCount++;
            }
        }

        _tables = new TableDirectory(_orderedTables);
        if (ephemeralCount == 0)
        {
            _ephemeralTables = [];
        }
        else
        {
            _ephemeralTables = new ITableStorage[ephemeralCount];
            int eIdx = 0;
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                if (_orderedTables[i].Schema.IsEphemeral)
                {
                    _ephemeralTables[eIdx++] = _orderedTables[i];
                }
            }
        }

        for (int i = 0; i < _orderedTables.Length; i++)
        {
            _orderedTables[i].BindForeignKeys(_tables.AsDictionary);
        }

        _snapshots = new SnapshotStore(_storageDevice);
        _wal = new WriteAheadLog(
            _storageDevice,
            options.MaxWalSegmentBytes,
            options.WalBufferBytes,
            options.SyncMode,
            _orderedTables,
            options.SchemaVersion);
        _tieredManager = new TieredStorageManager(_storageDevice, options, _orderedTables, _stateLock, timeProvider, isReadOnly: rescue is not null);
        this.Files = new DatabaseFileStore(this, _storageDevice, _timeProvider);
        this.Scheduler = new DatabaseScheduler(this, _timeProvider);
        this.Subscriptions = new DatabaseSubscriptionManager(this);

        for (int i = 0; i < _orderedTables.Length; i++)
        {
            _orderedTables[i].BindTieredStorage(_tieredManager, options.CompressSnapshots);
        }

        _directoryLock = rescue is not null ? null : preAcquiredDirectoryLock ?? TryAcquireDirectoryLock(_storageDevice);
        try
        {
            if (!deferInitialization)
            {
                this.Initialize();
            }
        }
        catch
        {
            // The caller never gets this instance, so nobody else can close what the open left behind.
            this.ReleaseAfterFailedOpen();
            throw;
        }
    }

    internal static IDisposable? TryAcquireDirectoryLock(IStorageDevice device)
    {
        IStorageDevice current = device;
        while (current is CipherStorageDevice cipher)
        {
            current = cipher.GetInnerDeviceForVerification();
        }

        return current is FileSystemStorageDevice fs ? fs.AcquireExclusiveLock() : null;
    }

    internal void Initialize()
    {
        using (ExclusiveScope scope = new(_ioGate, _stateLock))
        {
            if (_initialized)
            {
                return;
            }

            this.OpenStore();
        }

        if (_rescue is null && this.Options.AutoMigrateOnStartup && !_migrator.IsEmpty)
        {
            _ = this.Migrate();
        }

        this.StartMaintenanceTimers();
    }

    private void OpenStore()
    {
        if (_storageDevice is not CipherStorageDevice && DatabaseVaultFile.Exists(_storageDevice))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.KeyRequired,
                $"Encrypted database vault '{DatabaseVaultFile.VaultFileName}' was detected, but no encryption key was configured. Call UseEncryption(...) on the builder.");
        }

        _initialized = true;
        long openStart = Stopwatch.GetTimestamp();
        if (_rescue is null)
        {
            _tieredManager.PurgeSwapFiles();
            this.Files.CleanTempSpools();
        }

        this.RecoverState();
        _openTotalTime = Stopwatch.GetElapsedTime(openStart);
    }

    /// <summary>
    /// Rotates the encryption master key (KEK) protecting this database, optionally generating a new DEK and re-encrypting all stored files.
    /// </summary>
    /// <param name="newMasterKey">The new 32-byte master key.</param>
    /// <param name="reencryptFiles">
    /// <see langword="false"/> to re-wrap the existing DEK in <c>db.vault</c>;
    /// <see langword="true"/> to generate a brand-new DEK and re-encrypt all stored files.
    /// </param>
    public void RotateEncryptionKey(Bytes32 newMasterKey, bool reencryptFiles = false)
    {
        EncryptionKeyGuards.ValidateMasterKey(newMasterKey);

        using ExclusiveScope scope = this.EnterExclusive();
        if (_storageDevice is not CipherStorageDevice cipherDevice)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.InvalidConfiguration,
                "Cannot rotate encryption key because encryption-at-rest is not enabled on this data source.");
        }

        if (!reencryptFiles)
        {
            cipherDevice.RotateMasterKey(newMasterKey, reencryptFiles: false);
            return;
        }

        // First, because it copies the swap file and fails on a full disk, before anything else is closed.
        _tieredManager.SuspendSwapFile();

        // A cut off one may not even have a complete header, so it could not be encrypted again.
        _snapshots.DeleteUnfinishedSnapshots();
        _wal.SuspendActiveFile();
        _snapshots.SuspendOpenPageSources();
        try
        {
            cipherDevice.RotateMasterKey(newMasterKey, reencryptFiles: true);
        }
        finally
        {
            _wal.ResumeActiveFile();
        }
    }

    /// <summary>
    /// Evicts cold <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> data pages in LRU order
    /// until resident tiered memory is at or below <paramref name="targetResidentBytes"/>.
    /// </summary>
    /// <remarks>
    /// The <see cref="Options.DatabaseOptions.MinResidentPagesPerTieredTable"/> hottest pages of each table stay in memory. This
    /// frees memory and removes no data from disk: a page changed since the last checkpoint is written to
    /// <c>tier_swap.swp</c> or a numbered one such as <c>tier_swap2.swp</c> (encrypted when the store is encrypted), and that file can keep rows that
    /// are deleted or edited later. Call <see cref="CreateSnapshot(bool, bool)"/> with both arguments <see langword="true"/> to remove them.
    /// </remarks>
    /// <param name="targetResidentBytes">The target maximum resident bytes (<c>0</c> evicts all eligible cold pages).</param>
    /// <returns>The number of pages evicted to disk.</returns>
    public int EvictColdPages(long targetResidentBytes = 0L)
    {
        using ExclusiveScope scope = this.EnterExclusive();
        return _tieredManager.EvictToTarget(targetResidentBytes, this.Options.MinResidentPagesPerTieredTable);
    }

    /// <summary>
    /// Registers or clears a post-commit binary observer receiving committed LSN and <see cref="ChangeBatchFormat"/> encoded change bytes.
    /// </summary>
    /// <param name="observer">The observer callback, or <see langword="null"/> to detach.</param>
    public void SetCommitObserver(Action<LogSequenceNumber, ReadOnlySpan<byte>>? observer)
        => Volatile.Write(ref _commitObserver, observer);

    internal TableStorage<TKey, TRow>? TryResolveTableStorage<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => _tables.TryGetValue(TRow.Schema.Id, out ITableStorage? storage)
            ? storage as TableStorage<TKey, TRow>
            : null;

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
        using ReadScope scope = this.EnterRead();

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

        TResult result;
        using (this.EnterExclusive())
        {
            result = this.ExecuteTransactionCore(state, command, deferDiskFlush: false, out committedLsn);
        }

        this.PublishCommittedDeltas();
        return result;
    }

    /// <summary>
    /// Executes a concurrent read-only point-in-time query against the current committed state.
    /// </summary>
    /// <param name="reader">The read callback.</param>
    public void Read(Action<ReadOnlySnapshot> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        using ReadScope scope = this.EnterRead();
        reader(new ReadOnlySnapshot(_tables, this));
    }

    /// <summary>
    /// Executes a concurrent read-only point-in-time query returning a value.
    /// </summary>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TResult>(Func<ReadOnlySnapshot, TResult> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        using ReadScope scope = this.EnterRead();
        return reader(new ReadOnlySnapshot(_tables, this));
    }

    /// <summary>
    /// Executes a concurrent read-only point-in-time query with caller state and zero closure allocation.
    /// </summary>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <typeparam name="TResult">The result type.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="reader"/>.</param>
    /// <param name="reader">The read callback.</param>
    /// <returns>The value returned by <paramref name="reader"/>.</returns>
    public TResult Read<TState, TResult>(TState state, Func<ReadOnlySnapshot, TState, TResult> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        using ReadScope scope = this.EnterRead();
        return reader(new ReadOnlySnapshot(_tables, this), state);
    }

    /// <summary>
    /// Flushes any buffered Write-Ahead Log (WAL) frames to the underlying storage device without blocking concurrent readers.
    /// </summary>
    public void FlushWal()
    {
        this.ThrowIfStateLockHeld();
        if (this.IsDisposed || _rescue is not null || this.Options.SyncMode == WalSyncMode.Disabled)
        {
            return;
        }

        lock (_ioGate)
        {
            if (this.IsDisposed)
            {
                return;
            }

            _wal.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Captures a streaming point-in-time snapshot at <see cref="CurrentLsn"/> without blocking concurrent readers,
    /// then optionally prunes superseded WAL segments and older snapshot files.
    /// </summary>
    /// <param name="pruneWalSegments">Whether to delete closed or fully checkpointed WAL segments superseded by this snapshot.</param>
    /// <returns>The <see cref="LogSequenceNumber"/> captured by the snapshot.</returns>
    public LogSequenceNumber CreateSnapshot(bool pruneWalSegments = true)
        => this.CreateSnapshot(pruneWalSegments, purgeRetainedSnapshots: false);

    /// <summary>
    /// Captures a streaming point-in-time snapshot at <see cref="CurrentLsn"/> without blocking concurrent readers,
    /// then optionally prunes superseded WAL segments and retained older snapshot files.
    /// </summary>
    /// <param name="pruneWalSegments">Whether to delete closed or fully checkpointed WAL segments superseded by this snapshot.</param>
    /// <param name="purgeRetainedSnapshots">
    /// Whether to delete all older snapshots, so that only the newly created snapshot remains, and the swap file of Tiered tables.
    /// </param>
    /// <returns>The <see cref="LogSequenceNumber"/> captured by the snapshot.</returns>
    /// <remarks>
    /// <para>
    /// When both arguments are <see langword="true"/> and the call returns, no snapshot, log or swap file of the store contains
    /// rows that were deleted, or the previous content of rows that were changed, before the call. Any other checkpoint leaves
    /// such bytes in the retained snapshots and in the swap file. The files are deleted, not overwritten: the storage medium or
    /// a backup can still hold their blocks. Content of files kept by <see cref="Files"/> is not covered.
    /// </para>
    /// <para>
    /// A <see cref="Mvcc.MvccSnapshot"/> that is still open keeps its rows in memory until it is disposed, but not on disk. If the
    /// call throws, or the process ends before it returns, old files can remain: call it again. The swap file is also deleted
    /// when the store is opened and when it is closed.
    /// </para>
    /// <para>
    /// A purge throws when another program holds an old file so that it cannot be deleted. Any other checkpoint succeeds
    /// once its snapshot is in place, and the next one deletes such files.
    /// </para>
    /// </remarks>
    public LogSequenceNumber CreateSnapshot(bool pruneWalSegments, bool purgeRetainedSnapshots)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        this.ThrowIfReadOnly();
        this.ThrowIfStateLockHeld();

        lock (_ioGate)
        {
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            _undoLog.ThrowIfFailed();
            int retainCount = purgeRetainedSnapshots ? 1 : this.Options.RetainedSnapshotCount;
            return this.CreateSnapshotCore(retainCount, pruneWalSegments, purgeRetainedSnapshots);
        }
    }

    /// <param name="retainCount">The number of snapshots to keep.</param>
    /// <param name="pruneWalSegments">Whether log segments that are no longer needed are deleted.</param>
    /// <param name="purge">Whether data that was deleted must also leave the files.</param>
    /// <param name="holdsWriteLock">Whether the caller holds the state lock exclusively, so that no commit gets in between.</param>
    private LogSequenceNumber CreateSnapshotCore(int retainCount, bool pruneWalSegments, bool purge = false, bool holdsWriteLock = false)
    {
        _wal.Flush(flushToDisk: true);

        LogSequenceNumber snapLsn;
        string tempName = string.Empty;
        string finalName = string.Empty;
        bool skipWrite;
        bool replacePinnedFinal;

        if (!holdsWriteLock)
        {
            _stateLock.EnterReadLock();
        }

        try
        {
            snapLsn = _currentLsn;
            bool alreadyPinned = _snapshots.HasPinnedSnapshotAt(snapLsn);
            bool needsUpgrade = this.AnyTableNeedsDiskIndexUpgrade();

            // A page can be in the swap file although nothing was committed since the pinned snapshot (a rolled back
            // transaction touched it). A purge then writes the snapshot again, so that no page needs the swap file.
            // A snapshot with a damaged block is written again too, although nothing changed.
            skipWrite = alreadyPinned && !needsUpgrade && _tieredManager.DamagedPages.IsEmpty && (!purge || _tieredManager.TryPurgeUnusedSwapFile());
            replacePinnedFinal = alreadyPinned && !skipWrite;
            if (!skipWrite)
            {
                _snapshots.WriteSnapshotToTempFile(
                    snapLsn,
                    _orderedTables,
                    this.Options.CompressSnapshots,
                    out tempName,
                    out finalName,
                    this.Options.SchemaVersion);
            }
        }
        finally
        {
            if (!holdsWriteLock)
            {
                _stateLock.ExitReadLock();
            }
        }

        LogSequenceNumber oldestRetainedLsn = skipWrite
            ? _snapshots.PruneSnapshots(retainCount, purge)
            : _snapshots.CommitTempSnapshot(
                tempName,
                finalName,
                retainCount,
                _orderedTables,
                holdsWriteLock ? static action => action() : this.RunUnderWriteLock,
                replacePinnedFinal,
                purge);
        if (!skipWrite)
        {
            _tieredManager.DamagedPages.Clear();
        }

        if (purge && !skipWrite && !_tieredManager.TryPurgeUnusedSwapFile())
        {
            throw new InvalidOperationException("Tiered pages still use the swap file after the purging checkpoint.");
        }

        if (pruneWalSegments)
        {
            _wal.SealActiveSegmentIfAtOrBefore(snapLsn);
            _ = _wal.PruneSegmentsBefore(oldestRetainedLsn, purge);
            Volatile.Write(ref _checkpointedLsnValue, snapLsn.Value);
        }

        return snapLsn;
    }

    private bool AnyTableNeedsDiskIndexUpgrade()
    {
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            if (_orderedTables[i].NeedsDiskIndexUpgrade)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Enters the lock for a change to the store. Dispose the scope before calling <see cref="PublishCommittedDeltas"/>.
    /// </summary>
    internal ExclusiveScope EnterExclusive()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        this.ThrowIfReadOnly();
        this.ThrowIfStateLockHeld();

        ExclusiveScope scope = new(_ioGate, _stateLock);
        if (this.IsDisposed)
        {
            scope.Dispose();
            throw new ObjectDisposedException(nameof(DatabaseDataSource));
        }

        return scope;
    }

    /// <summary>
    /// Enters the lock for a read of committed rows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadScope EnterRead()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        _stateLock.EnterReadLock();
        ReadScope scope = new(_stateLock);
        if (this.IsDisposed || _undoLog.HasFailed)
        {
            scope.Dispose();
            ObjectDisposedException.ThrowIf(this.IsDisposed, this);
            _undoLog.ThrowIfFailed();
        }

        return scope;
    }

    /// <summary>
    /// Reads like <see cref="Read{TState, TResult}"/>, also for a caller that is inside a read or a transaction.
    /// </summary>
    internal TResult ReadNested<TState, TResult>(TState state, Func<ReadOnlySnapshot, TState, TResult> reader)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        return this.IsAnyStateLockHeld ? reader(new ReadOnlySnapshot(_tables), state) : this.Read(state, reader);
    }

    /// <summary>
    /// Runs <paramref name="command"/> in the transaction that the caller is inside, or in one of its own.
    /// </summary>
    internal TResult ExecuteNested<TState, TResult>(TState state, Func<DatabaseTransaction, TState, TResult> command)
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);
        return this.IsWriteLockHeld
            ? command(new DatabaseTransaction(_tables, _undoLog, _changeLog, _timeProvider), state)
            : this.ExecuteTransaction(state, command, out _);
    }

    /// <summary>
    /// Hands the changes of committed transactions to the subscriptions. The caller holds no lock.
    /// </summary>
    internal void PublishCommittedDeltas() => this.Subscriptions.FlushCommittedDeltas(_orderedTables);

    internal bool HasTable(TableId tableId) => _tables.ContainsKey(tableId);

    private void RunUnderWriteLock(Action action)
    {
        _stateLock.EnterWriteLock();
        try
        {
            action();
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    private void ThrowIfReadOnly()
    {
        if (_rescue is not null)
        {
            throw new InvalidOperationException(
                "This data source is a read-only view from a rescue open; copy its rows into a new store to modify them.");
        }
    }

    private void ThrowIfStateLockHeld()
    {
        if (_stateLock.IsReadLockHeld || _stateLock.IsWriteLockHeld)
        {
            throw new InvalidOperationException(
                "Cannot invoke write or I/O operations from inside an active ReadOnlySnapshot or DatabaseTransaction callback.");
        }
    }
}
