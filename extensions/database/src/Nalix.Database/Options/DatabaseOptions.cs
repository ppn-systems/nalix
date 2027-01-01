// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using Nalix.Abstractions;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Database.Options;

/// <summary>
/// Configuration options for the <c>Nalix.Database</c> storage and Write-Ahead Log (WAL) engine.
/// Binds from the <c>[Database]</c> section of Nalix's standard INI configuration file.
/// </summary>
[IniComment("Nalix.Database engine configuration — storage pages, WAL segments, buffering, and checkpoints")]
public sealed partial class DatabaseOptions : ConfigurationLoader, IValidatableConfiguration
{
    /// <summary>
    /// Gets or sets the optional file-system directory for WAL segments and snapshots.
    /// When empty and file-system storage is enabled, defaults to <c>Directories.DatabaseDirectory</c>.
    /// </summary>
    [IniComment("Optional WAL and snapshot directory path (empty = Directories.DatabaseDirectory)")]
    public string DirectoryPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the number of row slots allocated per typed storage page (minimum 64, maximum 65535).
    /// </summary>
    [IniComment("Number of row slots per typed DataPage (64..65535)")]
    public int PageSlotCapacity { get; set; } = 1024;

    /// <summary>
    /// Gets or sets the maximum size in bytes of a single Write-Ahead Log (WAL) segment before rolling over.
    /// </summary>
    [IniComment("Maximum WAL segment size in bytes (default 64 MiB)")]
    public long MaxWalSegmentBytes { get; set; } = 67108864L;

    /// <summary>
    /// Gets or sets the size in bytes of the pooled Write-Ahead Log (WAL) write buffer (minimum 4096).
    /// </summary>
    [IniComment("WAL write buffer size in bytes (minimum 4096)")]
    public int WalBufferBytes { get; set; } = 131072;

    /// <summary>
    /// Gets or sets the WAL durability synchronization mode.
    /// </summary>
    [IniComment("WAL sync mode: FlushPerCommit, Buffered, or Disabled")]
    public WalSyncMode SyncMode { get; set; } = WalSyncMode.FlushPerCommit;

    /// <summary>
    /// Gets or sets the recurring background flush interval in milliseconds when <see cref="SyncMode"/> is <see cref="WalSyncMode.Buffered"/>
    /// (<c>0</c> leaves flushing to <see cref="DatabaseDataSource.FlushWal"/>).
    /// </summary>
    /// <remarks>
    /// The data source runs the flush itself while it is open. Commits of the last interval can be lost when the process is
    /// killed. <see cref="DatabaseDataSource.GenerateReport"/> shows the failure of the last run, and the next run tries again.
    /// </remarks>
    [IniComment("Recurring WAL flush interval in milliseconds when SyncMode=Buffered (0 = manual FlushWal only)")]
    public int WalFlushIntervalMs { get; set; } = 50;

    /// <summary>
    /// Gets or sets the automatic snapshot and WAL pruning interval in seconds (<c>0</c> disables automatic checkpoints).
    /// </summary>
    /// <remarks>
    /// The data source runs the checkpoint itself while it is open, on a thread-pool thread, and skips it when nothing was
    /// committed since the last one. Writers wait while it runs; readers do not.
    /// <see cref="DatabaseDataSource.GenerateReport"/> shows the failure of the last run, and the next run tries again.
    /// </remarks>
    [IniComment("Automatic snapshot and WAL pruning interval in seconds (0 = disabled)")]
    public int AutoCheckpointIntervalSeconds { get; set; }

    /// <summary>
    /// Gets or sets the bounded queue capacity for <see cref="Concurrency.DatabasePartition"/>.
    /// </summary>
    [IniComment("Maximum queued partition write operations before backpressure applies")]
    public int PartitionQueueCapacity { get; set; } = 4096;

    /// <summary>
    /// Gets or sets the maximum number of queued transactions grouped into a single WAL flush batch in <see cref="Concurrency.DatabasePartition"/>.
    /// </summary>
    [IniComment("Maximum transactions grouped per partition group-commit batch (1..4096)")]
    public int MaxGroupCommitBatchSize { get; set; } = 64;

    /// <summary>
    /// Gets or sets the number of newest completed snapshot files retained on storage after checkpointing.
    /// </summary>
    [IniComment("Number of newest snapshot files retained after checkpoint pruning (minimum 1)")]
    public int RetainedSnapshotCount { get; set; } = 2;

    /// <summary>
    /// Gets or sets a value indicating whether snapshot chunks are compressed using Nalix LZ4.
    /// </summary>
    [IniComment("Enable LZ4 compression for snapshot chunks (true = enabled)")]
    public bool CompressSnapshots { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether compatible schema evolution (added columns with <c>[ColumnDefault]</c>,
    /// dropped columns, and lossless numeric widening) is applied automatically when loading older snapshots.
    /// </summary>
    [IniComment("Allow automatic compatible schema evolution when loading snapshots (false = strict)")]
    public bool AllowAutomaticSchemaUpgrade { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether pending registered migrations execute automatically when building <see cref="DatabaseDataSource"/>.
    /// </summary>
    [IniComment("Automatically run registered IDatabaseMigration steps on startup (true = enabled)")]
    public bool AutoMigrateOnStartup { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="DatabaseDataSource.Dispose"/> captures a final checkpoint snapshot
    /// and prunes superseded WAL segments on graceful shutdown.
    /// </summary>
    [IniComment("Capture a final checkpoint snapshot on graceful DatabaseDataSource.Dispose (false = WAL flush only)")]
    public bool CheckpointOnDispose { get; set; }

    /// <summary>
    /// Gets or sets the maximum RAM budget in bytes for <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> tables
    /// before cold data pages evict to disk (<c>0</c> disables automatic budget eviction).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The budget covers the resident data pages and the cached blocks of on-disk indexes of all Tiered tables together, as
    /// reported by <see cref="DatabaseDataSource.TieredResidentBytes"/>. It is applied when a transaction ends and, while
    /// reading, each time a page or an index block is loaded, so an application that only reads stays near it too, also in
    /// the middle of a scan. Reading a row of a page that is already in memory does no extra work.
    /// </para>
    /// <para>
    /// It is a target, not a hard limit. Above it stay the pages kept by <see cref="MinResidentPagesPerTieredTable"/>, one
    /// more page per Tiered table for every concurrent reader, index blocks of about an eighth of the budget while only
    /// reading, and every page a transaction touches until that transaction ends. Memory that an open
    /// <see cref="Mvcc.MvccSnapshot"/> holds (all rows of all tables at that moment) is not counted, and evicted memory is
    /// returned by the garbage collector, so the process can use more for a while.
    /// </para>
    /// <para>
    /// A page is loaded whole. A query that visits rows in an order unrelated to the order they were inserted in can load the
    /// same page again for many rows once the pages it needs do not fit in the budget; give such queries a larger budget.
    /// Choose a budget of many pages (<see cref="PageSlotCapacity"/> rows each).
    /// </para>
    /// </remarks>
    [IniComment("RAM target in bytes for Tiered tables, applied on commits and reads; cold pages above it evict to disk (0 = manual only)")]
    public long TieredMemoryBudgetBytes { get; set; }

    /// <summary>
    /// Gets or sets the minimum number of hottest data pages kept resident in RAM per
    /// <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> table during automatic budget eviction
    /// and by <see cref="DatabaseDataSource.EvictColdPages"/>.
    /// </summary>
    /// <remarks>
    /// These pages stay in memory even when they alone exceed <see cref="TieredMemoryBudgetBytes"/>. While reading, one more
    /// page per concurrent reader is kept as well, so that readers do not evict the pages the others are standing on.
    /// </remarks>
    [IniComment("Minimum hottest data pages retained in RAM per Tiered table during budget eviction (minimum 1)")]
    public int MinResidentPagesPerTieredTable { get; set; } = 2;

    /// <summary>
    /// Gets or sets a value indicating whether every <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/>
    /// snapshot page block is checksum-verified when the database opens (<see langword="true"/> by default).
    /// When <see langword="false"/> and on-disk indexes are present, verification is deferred to first access of each page.
    /// </summary>
    [IniComment("Verify every Tiered snapshot page block on open (true = verify all on open; false = verify on first access)")]
    public bool VerifyTieredPagesOnOpen { get; set; } = true;

    /// <summary>
    /// Gets or sets the recurring dispatch interval in milliseconds for durable <see cref="Scheduling.DatabaseScheduler"/>
    /// jobs when hosted by <see cref="Concurrency.DatabasePartition"/> (<c>0</c> disables automatic background dispatch).
    /// </summary>
    [IniComment("Recurring scheduler dispatch interval in ms for DatabasePartition (0 = manual DispatchDueJobs only)")]
    public int SchedulerTickIntervalMs { get; set; }

    /// <summary>
    /// Gets or sets the monotonic application schema version (<c>0</c> = unversioned).
    /// Opening a database written by a higher schema version fails with <see cref="Abstractions.Exceptions.DatabaseSchemaMismatchException"/>.
    /// </summary>
    [IniComment("Application schema version (0 = unversioned; opening a database from a higher version is rejected)")]
    public int SchemaVersion { get; set; }

    /// <summary>
    /// Creates a shallow copy of all configured options.
    /// </summary>
    internal DatabaseOptions Clone() => new()
    {
        DirectoryPath = this.DirectoryPath,
        PageSlotCapacity = this.PageSlotCapacity,
        MaxWalSegmentBytes = this.MaxWalSegmentBytes,
        WalBufferBytes = this.WalBufferBytes,
        SyncMode = this.SyncMode,
        WalFlushIntervalMs = this.WalFlushIntervalMs,
        AutoCheckpointIntervalSeconds = this.AutoCheckpointIntervalSeconds,
        PartitionQueueCapacity = this.PartitionQueueCapacity,
        MaxGroupCommitBatchSize = this.MaxGroupCommitBatchSize,
        RetainedSnapshotCount = this.RetainedSnapshotCount,
        CompressSnapshots = this.CompressSnapshots,
        AllowAutomaticSchemaUpgrade = this.AllowAutomaticSchemaUpgrade,
        AutoMigrateOnStartup = this.AutoMigrateOnStartup,
        CheckpointOnDispose = this.CheckpointOnDispose,
        TieredMemoryBudgetBytes = this.TieredMemoryBudgetBytes,
        MinResidentPagesPerTieredTable = this.MinResidentPagesPerTieredTable,
        VerifyTieredPagesOnOpen = this.VerifyTieredPagesOnOpen,
        SchedulerTickIntervalMs = this.SchedulerTickIntervalMs,
        SchemaVersion = this.SchemaVersion,
    };

    /// <summary>
    /// Validates the configuration options.
    /// </summary>
    public void Validate()
    {
        if (!Enum.IsDefined(this.SyncMode))
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.SyncMode),
                this.SyncMode,
                "SyncMode must be a defined WalSyncMode value.");
        }

        if (this.PageSlotCapacity < 64 || this.PageSlotCapacity > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.PageSlotCapacity),
                this.PageSlotCapacity,
                "PageSlotCapacity must be between 64 and 65535.");
        }

        if (this.MaxWalSegmentBytes < 4096L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.MaxWalSegmentBytes),
                this.MaxWalSegmentBytes,
                "MaxWalSegmentBytes must be at least 4096.");
        }

        if (this.WalBufferBytes < 4096 || !BitOperations.IsPow2((uint)this.WalBufferBytes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.WalBufferBytes),
                this.WalBufferBytes,
                "WalBufferBytes must be at least 4096 and a power of two.");
        }

        if (this.WalFlushIntervalMs < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.WalFlushIntervalMs),
                this.WalFlushIntervalMs,
                "WalFlushIntervalMs cannot be negative.");
        }

        if (this.AutoCheckpointIntervalSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.AutoCheckpointIntervalSeconds),
                this.AutoCheckpointIntervalSeconds,
                "AutoCheckpointIntervalSeconds cannot be negative.");
        }

        if (this.SchedulerTickIntervalMs < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.SchedulerTickIntervalMs),
                this.SchedulerTickIntervalMs,
                "SchedulerTickIntervalMs cannot be negative.");
        }

        if (this.SchemaVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.SchemaVersion),
                this.SchemaVersion,
                "SchemaVersion cannot be negative.");
        }

        if (this.PartitionQueueCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.PartitionQueueCapacity),
                this.PartitionQueueCapacity,
                "PartitionQueueCapacity must be at least 1.");
        }

        if (this.MaxGroupCommitBatchSize < 1 || this.MaxGroupCommitBatchSize > 4096)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.MaxGroupCommitBatchSize),
                this.MaxGroupCommitBatchSize,
                "MaxGroupCommitBatchSize must be between 1 and 4096.");
        }

        if (this.RetainedSnapshotCount < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.RetainedSnapshotCount),
                this.RetainedSnapshotCount,
                "RetainedSnapshotCount must be at least 1.");
        }

        if (this.TieredMemoryBudgetBytes < 0L)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.TieredMemoryBudgetBytes),
                this.TieredMemoryBudgetBytes,
                "TieredMemoryBudgetBytes cannot be negative.");
        }

        if (this.MinResidentPagesPerTieredTable < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(this.MinResidentPagesPerTieredTable),
                this.MinResidentPagesPerTieredTable,
                "MinResidentPagesPerTieredTable must be at least 1.");
        }
    }
}
