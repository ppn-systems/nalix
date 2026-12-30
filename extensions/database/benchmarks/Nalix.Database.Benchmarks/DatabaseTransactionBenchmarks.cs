// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using BenchmarkDotNet.Attributes;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Concurrency;
using Nalix.Database.Contracts.Replication;
using Nalix.Database.Options;
using Nalix.Environment.Memory;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Benchmarks;

[Config(typeof(DatabaseBenchmarkConfig))]
public class DatabaseTransactionBenchmarks : IDisposable
{
    private DatabaseDataSource _syncDb = null!;
    private DatabaseDataSource _bufferedDb = null!;
    private DatabasePartition _bufferedPartition = null!;
    private TaskManager _taskManager = null!;
    private ReplicaStore _replicaStore = null!;
    private byte[] _changeBatchPayload = null!;
    private ulong _replicaLsn;

    [GlobalSetup]
    public void Setup()
    {
        _syncDb = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, BenchAccount>()
            .Build();

        _ = _syncDb.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, BenchAccount>().Insert(new BenchAccount
            {
                Id = 1UL,
                Handle = "hot_player",
                Balance = 1000L,
                ShardId = 1U
            });
        });

        _bufferedDb = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.Buffered;
                opts.WalFlushIntervalMs = 0;
            })
            .RegisterTable<ulong, BenchAccount>()
            .Build();

        _ = _bufferedDb.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, BenchAccount>().Insert(new BenchAccount
            {
                Id = 1UL,
                Handle = "hot_player",
                Balance = 1000L,
                ShardId = 1U
            });
        });

        _taskManager = new TaskManager();
        _bufferedPartition = new DatabasePartition(_bufferedDb, _taskManager);

        _replicaStore = new ReplicaStore().RegisterTable<ulong, BenchAccount>();
        BenchAccount row = new() { Id = 1UL, Handle = "hot_player", Balance = 5000L, ShardId = 1U };
        int rowLen = BenchAccount.GetSerializedSize(in row);
        _changeBatchPayload = new byte[ChangeBatchFormat.EntryHeaderSize + rowLen];
        DataWriter writer = new(_changeBatchPayload);
        ChangeBatchFormat.WriteEntryHeader(ref writer, BenchAccount.Schema.Id, ChangeAction.Update, rowLen);
        BenchAccount.Write(ref writer, in row);
        _replicaLsn = 1UL;
    }

    [GlobalCleanup]
    public void Cleanup() => this.Dispose();

    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _bufferedPartition?.Dispose();
            _taskManager?.Dispose();
            _bufferedDb?.Dispose();
            _syncDb?.Dispose();
        }
    }

    [Benchmark(Baseline = true)]
    public LogSequenceNumber Transaction_Update_FlushPerCommit()
        => _syncDb.ExecuteTransaction(1L, static (tx, delta) =>
        {
            TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
            _ = accounts.TryFindByKey(1UL, out BenchAccount acc);
            acc.Balance += delta;
            _ = accounts.Update(in acc);
        });

    [Benchmark]
    public LogSequenceNumber Transaction_Update_BufferedWal()
        => _bufferedDb.ExecuteTransaction(1L, static (tx, delta) =>
        {
            TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
            _ = accounts.TryFindByKey(1UL, out BenchAccount acc);
            acc.Balance += delta;
            _ = accounts.Update(in acc);
        });

    [Benchmark]
    public ValueTask<LogSequenceNumber> Partition_ExecuteAsync_BufferedWal()
        => _bufferedPartition.ExecuteAsync(1L, static (tx, delta) =>
        {
            TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
            _ = accounts.TryFindByKey(1UL, out BenchAccount acc);
            acc.Balance += delta;
            _ = accounts.Update(in acc);
        });

    [Benchmark]
    public void ReplicaStore_ApplyChangeBatch_ZeroAlloc()
    {
        _replicaLsn++;
        _replicaStore.ApplyChangeBatch(new LogSequenceNumber(_replicaLsn), _changeBatchPayload);
    }
}
