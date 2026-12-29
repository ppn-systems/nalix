// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Hosting.Partitions;

namespace Nalix.Database.Hosting.Tests.Partitions;

[Table("part_counters", IsPublic = true)]
public partial struct PartitionCounter
{
    [Key]
    public ulong Id;
    public int Value;
}

public sealed class PartitionWorkerTests
{
    [Fact]
    public async Task ExecuteTransactionAsync_WithConcurrentWriters_SerializesWithoutRaces()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, PartitionCounter>()
            .Build();

        _ = db.ExecuteTransaction(tx =>
        {
            _ = tx.Table<ulong, PartitionCounter>().Insert(new PartitionCounter { Id = 1UL, Value = 0 });
        });

        await using PartitionWorker worker = new(db);

        Task[] tasks = new Task[100];
        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = worker.ExecuteTransactionAsync(static tx =>
            {
                TableSet<ulong, PartitionCounter> table = tx.Table<ulong, PartitionCounter>();
                _ = table.TryFindByKey(1UL, out PartitionCounter current);
                current.Value++;
                _ = table.Update(in current);
                return ReadOnlyMemory<byte>.Empty;
            }).AsTask();
        }

        await Task.WhenAll(tasks);

        int finalValue = worker.Read(static snap =>
        {
            _ = snap.TryFindByKey<ulong, PartitionCounter>(1UL, out PartitionCounter row);
            return row.Value;
        });

        Assert.Equal(100, finalValue);
    }
}
