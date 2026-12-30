// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests.Concurrency;

[Table("part_counters")]
public partial struct PartitionCounter
{
    [Key]
    public ulong Id;
    public int Value;
}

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
}
