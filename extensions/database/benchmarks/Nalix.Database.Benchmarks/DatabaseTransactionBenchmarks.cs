// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using BenchmarkDotNet.Attributes;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Benchmarks;

[Config(typeof(DatabaseBenchmarkConfig))]
public sealed class DatabaseTransactionBenchmarks : IDisposable
{
    private string _tempDir = null!;
    private DatabaseDataSource _volatileDb = null!;
    private DatabaseDataSource _bufferedMemDb = null!;
    private DatabaseDataSource _bufferedDiskDb = null!;
    private DatabaseDataSource _groupCommitDiskDb = null!;
    private DatabasePartition _groupCommitPartition = null!;
    private TaskManager _taskManager = null!;
    private ValueTask<LogSequenceNumber>[] _batchTasks = null!;

    [GlobalSetup]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "nlxdb_bench_" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(_tempDir);

        _volatileDb = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<ulong, BenchAccount>()
            .Build();
        SeedAccount(_volatileDb);

        _bufferedMemDb = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.Buffered;
                opts.WalFlushIntervalMs = 0;
            })
            .RegisterTable<ulong, BenchAccount>()
            .Build();
        SeedAccount(_bufferedMemDb);

        _bufferedDiskDb = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.Buffered;
                opts.WalFlushIntervalMs = 0;
            })
            .UseDirectory(Path.Combine(_tempDir, "buffered_disk"))
            .RegisterTable<ulong, BenchAccount>()
            .Build();
        SeedAccount(_bufferedDiskDb);

        _groupCommitDiskDb = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.FlushPerCommit;
                opts.MaxGroupCommitBatchSize = 64;
            })
            .UseDirectory(Path.Combine(_tempDir, "group_commit_disk"))
            .RegisterTable<ulong, BenchAccount>()
            .Build();
        SeedAccount(_groupCommitDiskDb);

        _taskManager = new TaskManager();
        _groupCommitPartition = new DatabasePartition(_groupCommitDiskDb, _taskManager);
        _batchTasks = new ValueTask<LogSequenceNumber>[64];
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        _ = _bufferedMemDb?.CreateSnapshot(pruneWalSegments: true);
        _ = _bufferedDiskDb?.CreateSnapshot(pruneWalSegments: true);
        _ = _groupCommitDiskDb?.CreateSnapshot(pruneWalSegments: true);
    }

    [GlobalCleanup]
    public void Cleanup() => this.Dispose();

    public void Dispose()
    {
        _groupCommitPartition?.Dispose();
        _taskManager?.Dispose();
        _groupCommitDiskDb?.Dispose();
        _bufferedDiskDb?.Dispose();
        _bufferedMemDb?.Dispose();
        _volatileDb?.Dispose();

        if (!string.IsNullOrEmpty(_tempDir) && Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Benchmark(Baseline = true)]
    public LogSequenceNumber Transaction_Update_VolatileMemory()
        => _volatileDb.ExecuteTransaction(1L, static (tx, delta) =>
        {
            TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
            _ = accounts.TryFindByKey(1UL, out BenchAccount acc);
            acc.Balance += delta;
            _ = accounts.Update(in acc);
        });

    [Benchmark]
    public LogSequenceNumber Transaction_Update_BufferedWal_InMemory()
        => _bufferedMemDb.ExecuteTransaction(1L, static (tx, delta) =>
        {
            TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
            _ = accounts.TryFindByKey(1UL, out BenchAccount acc);
            acc.Balance += delta;
            _ = accounts.Update(in acc);
        });

    [Benchmark]
    public LogSequenceNumber Transaction_Update_BufferedWal_Disk()
        => _bufferedDiskDb.ExecuteTransaction(1L, static (tx, delta) =>
        {
            TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
            _ = accounts.TryFindByKey(1UL, out BenchAccount acc);
            acc.Balance += delta;
            _ = accounts.Update(in acc);
        });

    [Benchmark(OperationsPerInvoke = 64)]
    [SuppressMessage(
        "Reliability",
        "CA2012:Use ValueTasks correctly",
        Justification = "Each ValueTask in the pre-allocated array is awaited exactly once.")]
    public async Task Partition_GroupCommit64_FlushPerCommit_Disk()
    {
        for (int i = 0; i < 64; i++)
        {
            _batchTasks[i] = _groupCommitPartition.ExecuteAsync(1L, static (tx, delta) =>
            {
                TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
                _ = accounts.TryFindByKey(1UL, out BenchAccount acc);
                acc.Balance += delta;
                _ = accounts.Update(in acc);
            });
        }

        for (int i = 0; i < 64; i++)
        {
            _ = await _batchTasks[i].ConfigureAwait(false);
        }
    }

    private static void SeedAccount(DatabaseDataSource db)
    {
        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, BenchAccount>().Insert(new BenchAccount
            {
                Id = 1UL,
                Handle = "hot_player",
                Balance = 1000L,
                ShardId = 1U
            });
        });
    }
}
