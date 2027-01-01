// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Concurrency;
using Nalix.Database.Files;
using Nalix.Database.Mvcc;
using Nalix.Database.Scheduling;
using Nalix.Database.Subscriptions;

namespace Nalix.Database;

/// <summary>
/// Entity Framework-style base class representing a typed database session bound to a <see cref="DatabaseDataSource"/>
/// and optional <see cref="DatabasePartition"/>.
/// </summary>
public abstract class DatabaseContext : IDisposable, IAsyncDisposable
{
    private readonly bool _ownsDataSource;
    private int _disposed;

    /// <summary>Gets the underlying <see cref="DatabaseDataSource"/>.</summary>
    public DatabaseDataSource DataSource { get; }

    /// <summary>Gets the optional <see cref="DatabasePartition"/> used for asynchronous writes.</summary>
    public DatabasePartition? Partition { get; private set; }

    /// <summary>Gets the content-addressed external file store (<see cref="DatabaseFileStore"/>).</summary>
    public DatabaseFileStore Files => this.DataSource.Files;

    /// <summary>Gets the durable database-backed job scheduler (<see cref="DatabaseScheduler"/>).</summary>
    public DatabaseScheduler Scheduler => this.DataSource.Scheduler;

    /// <summary>Gets the incremental table subscription manager (<see cref="DatabaseSubscriptionManager"/>).</summary>
    public DatabaseSubscriptionManager Subscriptions => this.DataSource.Subscriptions;

    /// <summary>Gets a value indicating whether encryption-at-rest is active on the underlying data source.</summary>
    public bool IsEncrypted => this.DataSource.IsEncrypted;

    /// <summary>Gets the approximate RAM in bytes currently held by resident tiered data pages.</summary>
    public long TieredResidentBytes => this.DataSource.TieredResidentBytes;

    /// <summary>Gets an estimate of the RAM in bytes held by key maps and secondary indexes; see <see cref="DatabaseDataSource.IndexResidentBytes"/>.</summary>
    public long IndexResidentBytes => this.DataSource.IndexResidentBytes;

    /// <summary>Gets the number of cold tiered data pages currently evicted to disk.</summary>
    public int EvictedPageCount => this.DataSource.EvictedPageCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseContext"/> class.
    /// </summary>
    /// <param name="dataSource">The backing database data source.</param>
    /// <param name="partition">The optional partition serializer.</param>
    /// <param name="ownsDataSource">Whether disposing this context disposes <paramref name="dataSource"/>.</param>
    protected DatabaseContext(DatabaseDataSource dataSource, DatabasePartition? partition = null, bool ownsDataSource = false)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        this.DataSource = dataSource;
        this.Partition = partition;
        _ownsDataSource = ownsDataSource;
    }

    /// <summary>
    /// Creates, configures, seeds, and migrates a standalone <typeparamref name="TContext"/> instance.
    /// </summary>
    /// <typeparam name="TContext">The source-generated <see cref="DatabaseContext"/> type.</typeparam>
    /// <param name="configure">Optional builder configuration callback.</param>
    /// <returns>An initialized <typeparamref name="TContext"/> instance owning its <see cref="DatabaseDataSource"/>.</returns>
    public static TContext Create<TContext>(Action<DatabaseDataSourceBuilder>? configure = null)
        where TContext : DatabaseContext, IDatabaseContext<TContext>
    {
        DatabaseDataSourceBuilder builder = new();
        TContext.ConfigureTables(builder);
        configure?.Invoke(builder);

        DatabaseDataSource? dataSource = builder.BuildDeferred();
        try
        {
            TContext context = TContext.CreateInstance(dataSource, partition: null, ownsDataSource: true);
            context.ConfigureAndInitializeDataSource(!builder.HasExplicitSchemaUpgrade);
            dataSource = null;
            return context;
        }
        finally
        {
            dataSource?.Dispose();
        }
    }

    /// <summary>
    /// Applies any pending registered migrations atomically.
    /// </summary>
    /// <returns>The number of migrations applied.</returns>
    public int Migrate() => this.DataSource.Migrate();

    /// <summary>Returns the ordered list of applied migration identifiers.</summary>
    public IReadOnlyList<string> GetAppliedMigrations() => this.DataSource.GetAppliedMigrations();

    /// <summary>Returns the ordered list of pending migration identifiers.</summary>
    public IReadOnlyList<string> GetPendingMigrations() => this.DataSource.GetPendingMigrations();

    /// <summary>Captures a streaming checkpoint snapshot at the current LSN.</summary>
    public LogSequenceNumber CreateSnapshot(bool pruneWalSegments = true)
        => this.DataSource.CreateSnapshot(pruneWalSegments);

    /// <summary>
    /// Captures a streaming checkpoint snapshot at the current LSN, optionally pruning superseded WAL segments and retained older snapshots.
    /// </summary>
    /// <param name="pruneWalSegments">Whether to delete closed or fully checkpointed WAL segments.</param>
    /// <param name="purgeRetainedSnapshots">Whether to delete all older snapshots so only the new snapshot remains, and the swap file of Tiered tables.</param>
    /// <returns>The <see cref="LogSequenceNumber"/> captured by the snapshot.</returns>
    /// <remarks>See <see cref="DatabaseDataSource.CreateSnapshot(bool, bool)"/> for which deleted bytes this removes from disk.</remarks>
    public LogSequenceNumber CreateSnapshot(bool pruneWalSegments, bool purgeRetainedSnapshots)
        => this.DataSource.CreateSnapshot(pruneWalSegments, purgeRetainedSnapshots);

    /// <summary>Flushes any buffered WAL frames to the storage device.</summary>
    public void FlushWal() => this.DataSource.FlushWal();

    /// <summary>
    /// Rotates the encryption master key (KEK) protecting this database context.
    /// </summary>
    /// <param name="newMasterKey">The new 32-byte master key.</param>
    /// <param name="reencryptFiles">
    /// <see langword="false"/> to re-wrap the existing DEK in <c>db.vault</c>;
    /// <see langword="true"/> to generate a brand-new DEK and re-encrypt all stored files.
    /// </param>
    public void RotateEncryptionKey(Bytes32 newMasterKey, bool reencryptFiles = false)
        => this.DataSource.RotateEncryptionKey(newMasterKey, reencryptFiles);

    /// <summary>
    /// Evicts cold <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> data pages in LRU order
    /// until resident tiered memory is at or below <paramref name="targetResidentBytes"/>.
    /// </summary>
    /// <remarks>See <see cref="DatabaseDataSource.EvictColdPages"/>: eviction frees memory and removes no data from disk.</remarks>
    public int EvictColdPages(long targetResidentBytes = 0L)
        => this.DataSource.EvictColdPages(targetResidentBytes);

    /// <summary>
    /// Builds <paramref name="builder"/>, creates an attached <see cref="DatabasePartition"/>, applies <see cref="OnModelCreating"/>
    /// migrations prior to state recovery, and returns the initialized hosted runtime tuple.
    /// </summary>
    /// <typeparam name="TContext">The source-generated <see cref="DatabaseContext"/> type.</typeparam>
    /// <param name="builder">The configured data source builder.</param>
    /// <param name="partitionFactory">Creates the <see cref="DatabasePartition"/> bound to the data source.</param>
    /// <returns>The initialized context, data source, and partition instances.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static (TContext Context, DatabaseDataSource DataSource, DatabasePartition Partition) CreateHosted<TContext>(
        DatabaseDataSourceBuilder builder,
        Func<DatabaseDataSource, DatabasePartition> partitionFactory)
        where TContext : DatabaseContext, IDatabaseContext<TContext>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(partitionFactory);

        DatabaseDataSource? dataSource = builder.BuildDeferred();
        DatabasePartition? partition = null;
        TContext? context = null;

        try
        {
            context = TContext.CreateInstance(dataSource, partition: null, ownsDataSource: false);
            context.ConfigureAndInitializeDataSource(!builder.HasExplicitSchemaUpgrade);
            partition = partitionFactory(dataSource);
            context.AttachPartition(partition);

            (TContext, DatabaseDataSource, DatabasePartition) result = (context, dataSource, partition);
            context = null;
            partition = null;
            dataSource = null;
            return result;
        }
        finally
        {
            context?.Dispose();
            partition?.Dispose();
            dataSource?.Dispose();
        }
    }

    internal void AttachPartition(DatabasePartition partition)
    {
        ArgumentNullException.ThrowIfNull(partition);
        this.Partition = partition;
    }

    /// <summary>
    /// Throws <see cref="ObjectDisposedException"/> if this context has been disposed.
    /// </summary>
    protected internal void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    internal void ConfigureAndInitializeDataSource(bool allowImplicitSchemaUpgrade)
    {
        DatabaseModelBuilder modelBuilder = new();
        this.OnModelCreating(modelBuilder);
        this.DataSource.ConfigurePreRecoveryMigrations(modelBuilder.Migrations, allowImplicitSchemaUpgrade);
        this.DataSource.Initialize();
        modelBuilder.ApplySeeds(this.DataSource);
    }

    /// <summary>
    /// Verifies the checksums of every evicted <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/>
    /// snapshot page block, swap image, and on-disk index leaf block without loading them into resident memory.
    /// </summary>
    public void VerifyTieredIntegrity() => this.DataSource.VerifyTieredIntegrity();

    /// <summary>
    /// Captures a lock-free Copy-on-Write <see cref="MvccSnapshot"/> at the current committed LSN.
    /// </summary>
    /// <returns>An owned <see cref="MvccSnapshot"/> that must be disposed when finished.</returns>
    public MvccSnapshot CaptureMvccSnapshot()
        => this.DataSource.CaptureMvccSnapshot();

    /// <summary>
    /// Seeks directly via WAL <c>.idx</c> offset indexes and streams committed WAL frames strictly after <paramref name="afterLsn"/>.
    /// </summary>
    /// <param name="afterLsn">The exclusive lower-bound log sequence number.</param>
    /// <param name="callback">Callback invoked for each committed WAL frame.</param>
    /// <returns>The number of committed WAL frames replayed.</returns>
    public int ReplayCommitsFrom(LogSequenceNumber afterLsn, WalCommitReplayCallback callback)
        => this.DataSource.ReplayCommitsFrom(afterLsn, callback);

    /// <summary>
    /// Returns a zero-allocation <see cref="DatabaseTable{TKey, TRow}"/> handle bound to this context.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
    /// <returns>A bound <see cref="DatabaseTable{TKey, TRow}"/> handle.</returns>
    protected DatabaseTable<TKey, TRow> Set<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>
        => new(this);

    /// <summary>
    /// Override to configure seed data and migrations via <paramref name="modelBuilder"/>.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    protected virtual void OnModelCreating(DatabaseModelBuilder modelBuilder)
    {
    }

    /// <summary>Releases resources owned by this context.</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsDataSource)
        {
            this.DataSource.Dispose();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        this.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
