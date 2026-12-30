// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests.Concurrency;

public sealed class DatabasePartitionTests
{
    [Fact]
    public async Task ExecuteAsync_WithConcurrentWriters_SerializesViaTaskManagerWorker()
    {
        using TaskManager taskManager = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, PartitionCounter>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, PartitionCounter>().Insert(new PartitionCounter { Id = 1UL, Value = 0 });
        });

        await using DatabasePartition partition = new(db, taskManager);

        Task[] tasks = new Task[100];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = partition.ExecuteAsync(1UL, static (tx, id) =>
            {
                TableSet<ulong, PartitionCounter> table = tx.Table<ulong, PartitionCounter>();
                _ = table.TryFindByKey(id, out PartitionCounter current);
                current.Value++;
                _ = table.Update(in current);
            }).AsTask();
        }

        await Task.WhenAll(tasks);

        int finalValue = partition.Read(static snap =>
        {
            _ = snap.TryFindByKey<ulong, PartitionCounter>(1UL, out PartitionCounter row);
            return row.Value;
        });

        Assert.Equal(100, finalValue);
        Assert.True(partition.WorkerHandle.Progress >= 100L);
    }

    [Fact]
    public async Task BufferedSyncMode_WithRecurringTaskManagerFlush_DrainsWalBuffer()
    {
        using TaskManager taskManager = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.Buffered;
                opts.WalFlushIntervalMs = 20;
            })
            .RegisterTable<ulong, PartitionCounter>()
            .Build();

        await using DatabasePartition partition = new(db, taskManager);

        _ = await partition.ExecuteAsync(static tx =>
        {
            _ = tx.Table<ulong, PartitionCounter>().Insert(new PartitionCounter { Id = 1UL, Value = 7 });
        });

        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            string report = db.GenerateReport();
            if (report.Contains("walBuffered=0B", StringComparison.Ordinal))
            {
                break;
            }

            await Task.Delay(10);
        }

        Assert.Contains("walBuffered=0B", db.GenerateReport(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WithFlushPerCommitAndConcurrentReaders_CompletesAllTransactions()
    {
        using TaskManager taskManager = new();
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.FlushPerCommit;
                opts.MaxGroupCommitBatchSize = 32;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, ArenaPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, ArenaPlayer>().Insert(new ArenaPlayer
            {
                Id = 1UL,
                Name = "counter",
                GuildId = 1U,
                Score = 0,
                Badge = ReadOnlyMemory<byte>.Empty
            });
        });

        await using DatabasePartition partition = new(db, taskManager);

        Task[] writers = new Task[120];
        for (int i = 0; i < writers.Length; i++)
        {
            writers[i] = partition.ExecuteAsync(1UL, static (tx, id) =>
            {
                TableSet<ulong, ArenaPlayer> table = tx.Table<ulong, ArenaPlayer>();
                _ = table.TryFindByKey(id, out ArenaPlayer row);
                row.Score++;
                _ = table.Update(in row);
            }).AsTask();
        }

        Task[] readers = new Task[8];
        for (int r = 0; r < readers.Length; r++)
        {
            readers[r] = Task.Run(() =>
            {
                for (int k = 0; k < 200; k++)
                {
                    _ = db.Read(static snap =>
                    {
                        _ = snap.TryFindByKey<ulong, ArenaPlayer>(1UL, out ArenaPlayer row);
                        return row.Score;
                    });
                }
            });
        }

        await Task.WhenAll(writers);
        await Task.WhenAll(readers);

        int finalScore = partition.Read(static snap =>
        {
            _ = snap.TryFindByKey<ulong, ArenaPlayer>(1UL, out ArenaPlayer row);
            return row.Score;
        });

        Assert.Equal(120, finalScore);
    }

    [Fact]
    public async Task ExecuteAsync_WhenWalFlushFails_RollsBackRamAndWalAndSkipsObserver()
    {
        using TaskManager taskManager = new();
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.FlushPerCommit;
                opts.MaxGroupCommitBatchSize = 16;
            })
            .UseStorageDevice(device)
            .RegisterTable<HardeningFaction>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "Initial" });
        });

        int observerCalls = 0;
        db.SetCommitObserver((_, _) => Interlocked.Increment(ref observerCalls));

        await using DatabasePartition partition = new(db, taskManager);

        using ManualResetEventSlim blockerEntered = new(false);
        using ManualResetEventSlim releaseBlocker = new(false);

        Task<LogSequenceNumber> blockerTask = partition.ExecuteAsync(
            (blockerEntered, releaseBlocker),
            static (_, gates) =>
            {
                gates.blockerEntered.Set();
                gates.releaseBlocker.Wait();
            }).AsTask();

        Assert.True(blockerEntered.Wait(TimeSpan.FromSeconds(5)));

        device.ArmFlushFailure();
        Task<LogSequenceNumber>[] batch =
        [
            partition.ExecuteAsync(static tx =>
            {
                _ = tx.Insert(new HardeningFaction { Id = 2U, Name = "Batch2" });
            }).AsTask(),
            partition.ExecuteAsync(static tx =>
            {
                _ = tx.Insert(new HardeningFaction { Id = 3U, Name = "Batch3" });
            }).AsTask()
        ];

        releaseBlocker.Set();
        _ = await blockerTask;

        for (int i = 0; i < batch.Length; i++)
        {
            _ = await Assert.ThrowsAsync<IOException>(async () => await batch[i]);
        }

        Assert.Equal(1UL, db.CurrentLsn.Value);
        Assert.Equal(0, observerCalls);
        db.Read(static snap =>
        {
            Assert.Equal(1, snap.Count<HardeningFaction>());
            Assert.False(snap.TryFindByKey<uint, HardeningFaction>(2U, out _));
            Assert.False(snap.TryFindByKey<uint, HardeningFaction>(3U, out _));
        });

        LogSequenceNumber okLsn = await partition.ExecuteAsync(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 4U, Name = "Recovered" });
        });
        Assert.Equal(2UL, okLsn.Value);
        Assert.Equal(1, observerCalls);
    }

    [Fact]
    public async Task ExecuteAsync_WhenSecondTransactionThrowsAndFlushFails_PreservesOriginalRow()
    {
        using TaskManager taskManager = new();
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.FlushPerCommit;
                opts.MaxGroupCommitBatchSize = 16;
            })
            .UseStorageDevice(device)
            .RegisterTable<RegChildRow>()
            .RegisterTable<RegParentRow>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new RegParentRow { Id = 1U });
            _ = tx.Insert(new RegChildRow { Code = "A", ParentId = 1U });
            _ = tx.Insert(new RegChildRow { Code = "B", ParentId = 1U });
        });

        await using DatabasePartition partition = new(db, taskManager);

        using ManualResetEventSlim gateEntered = new(false);
        using ManualResetEventSlim gateRelease = new(false);
        Task<LogSequenceNumber> gateTask = partition.ExecuteAsync(
            (gateEntered, gateRelease),
            static (_, g) =>
            {
                g.gateEntered.Set();
                g.gateRelease.Wait();
            }).AsTask();

        Assert.True(gateEntered.Wait(TimeSpan.FromSeconds(5)));

        device.ArmFlushFailure();
        Task<LogSequenceNumber> tx1 = partition.ExecuteAsync(static tx =>
        {
            _ = tx.Update(new RegChildRow { Id = 1UL, Code = "A_MUTATED", ParentId = 1U });
        }).AsTask();

        Task<LogSequenceNumber> tx2 = partition.ExecuteAsync(static tx =>
        {
            _ = tx.Insert(new RegChildRow { Code = "B", ParentId = 1U });
        }).AsTask();

        Task<LogSequenceNumber> tx3 = partition.ExecuteAsync(static tx =>
        {
            _ = tx.Update(new RegChildRow { Id = 2UL, Code = "B_MUTATED", ParentId = 1U });
        }).AsTask();

        gateRelease.Set();
        _ = await gateTask;

        _ = await Assert.ThrowsAsync<IOException>(async () => await tx1);
        _ = await Assert.ThrowsAsync<DuplicateKeyException>(async () => await tx2);
        _ = await Assert.ThrowsAsync<IOException>(async () => await tx3);

        db.Read(static snap =>
        {
            Assert.True(snap.TryFindByKey<ulong, RegChildRow>(1UL, out RegChildRow c1));
            Assert.Equal("A", c1.Code);

            Assert.True(snap.TryFindByKey<ulong, RegChildRow>(2UL, out RegChildRow c2));
            Assert.Equal("B", c2.Code);
        });
    }
}
