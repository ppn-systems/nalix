// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Concurrency;
using Nalix.Database.Files;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Environment.Memory;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests;

[Table("reg_tiered_logs", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct RegTieredLogRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    public string Payload;
}

[Table("reg_composite_strings")]
[Index(nameof(Tag), nameof(Rank), IsOrdered = true)]
public partial struct RegCompositeStringRow
{
    [Key]
    public uint Id;

    public string Tag;

    public int Rank;
}

[Table("reg_parent")]
public partial struct RegParentRow
{
    [Key]
    public uint Id;
}

[Table("reg_child")]
public partial struct RegChildRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Code;

    [ForeignKey(typeof(RegParentRow), OnDelete = ReferentialAction.Restrict)]
    public uint ParentId;
}

public sealed class EngineEdgeCaseRegressionTests
{
    [Fact]
    public async Task CreateSnapshot_ConcurrentWithMultiThreadedTieredReads_NeverCorruptsOrDoubleReturns()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = 4096L;
                opts.MinResidentPagesPerTieredTable = 2;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<RegTieredLogRow>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (int i = 1; i <= 400; i++)
            {
                _ = table.Insert(new RegTieredLogRow { Payload = $"tiered_str_{i}" });
            }
        });

        Assert.True(db.EvictedPageCount > 0);
        int baselineEvicted = db.EvictedPageCount;

        using CancellationTokenSource cts = new();
        Task snapshotTask = Task.Run(() =>
        {
            for (int i = 0; i < 6 && !cts.IsCancellationRequested; i++)
            {
                _ = db.CreateSnapshot(pruneWalSegments: false);
            }
        }, cts.Token);

        Task[] readers = new Task[6];
        for (int t = 0; t < readers.Length; t++)
        {
            readers[t] = Task.Run(() =>
            {
                for (int r = 0; r < 10; r++)
                {
                    db.Read(static snap =>
                    {
                        for (ulong id = 1UL; id <= 400UL; id += 40UL)
                        {
                            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(id, out RegTieredLogRow row));
                            Assert.Equal($"tiered_str_{id}", row.Payload);
                        }
                    });
                }
            });
        }

        await Task.WhenAll([snapshotTask, .. readers]);

        _ = db.EvictColdPages(0L);
        string? tierFile = null;
        IReadOnlyList<string> files = device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].StartsWith("tier_", StringComparison.Ordinal) && files[i].EndsWith(".pag", StringComparison.Ordinal))
            {
                tierFile = files[i];
                break;
            }
        }

        Assert.NotNull(tierFile);
        int evictedBeforeCorrupt = db.EvictedPageCount;
        Assert.True(evictedBeforeCorrupt >= baselineEvicted);

        device.CorruptFileByte(tierFile!, offset: 16L);
        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            db.Read(static snap =>
            {
                foreach (RegTieredLogRow _ in snap.Scan<RegTieredLogRow>())
                {
                }
            });
        });

        Assert.Equal(evictedBeforeCorrupt, db.EvictedPageCount);
    }

    [Fact]
    public async Task PartitionGroupCommit_WhenSecondTxThrowsAndFlushFails_PreservesFirstTxOriginalRow()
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

    [Fact]
    public void FileStore_WhenPutInsideRolledBackTxThenReuploadedCompressed_KeepsConsistentMetadataAndReadablePayload()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<RegParentRow>()
            .Build();

        byte[] payload = new byte[512];
        Array.Fill(payload, (byte)'Z');

        _ = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteTransaction((db, payload), static (tx, s) =>
            {
                _ = s.db.Files.Put(s.payload, "uncompressed_aborted.bin", compress: false);
                throw new InvalidOperationException("Abort after Put");
            }));

        Assert.Equal(0, db.Files.Count);

        BlobId id = db.Files.Put(payload, "compressed_committed.bin", compress: true);
        Assert.Equal(1, db.Files.Count);
        Assert.True(db.Files.TryGetInfo(id, out StoredFileRow info));
        Assert.True(info.IsCompressed);

        using BufferLease lease = db.Files.ReadLease(id);
        Assert.True(lease.Span.SequenceEqual(payload));
    }

    [Fact]
    public void OrderedCompositeStringIndex_WithUnicodeAndCultureSensitiveStrings_OrdersOrdinally()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<RegCompositeStringRow>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<uint, RegCompositeStringRow> t = tx.Table<uint, RegCompositeStringRow>();
            _ = t.Insert(new RegCompositeStringRow { Id = 1U, Tag = "b", Rank = 10 });
            _ = t.Insert(new RegCompositeStringRow { Id = 2U, Tag = "A", Rank = 20 });
            _ = t.Insert(new RegCompositeStringRow { Id = 3U, Tag = "a", Rank = 5 });
            _ = t.Insert(new RegCompositeStringRow { Id = 4U, Tag = "B", Rank = 1 });
        });

        db.Read(static snap =>
        {
            // Ordinal order: "A" (65) < "B" (66) < "a" (97) < "b" (98)
            List<uint> ids = [];
            foreach (RegCompositeStringRow row in snap.QueryRange<uint, RegCompositeStringRow, (string, int)>(
                RegCompositeStringRow.IndexByTagAndRank,
                ("A", 0),
                ("Z", int.MaxValue)))
            {
                ids.Add(row.Id);
            }

            Assert.Equal([2U, 4U], ids);
        });
    }

    [Fact]
    public void AutoIncrement_WhenInsertFailsUniqueOrForeignKeyAndIsCaught_DoesNotBurnIds()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<RegParentRow>()
            .RegisterTable<RegChildRow>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new RegParentRow { Id = 1U });
            RegChildRow first = tx.Insert(new RegChildRow { Code = "DUP", ParentId = 1U });
            Assert.Equal(1UL, first.Id);

            _ = Assert.Throws<DuplicateKeyException>(() =>
                tx.Insert(new RegChildRow { Code = "DUP", ParentId = 1U }));

            _ = Assert.Throws<ForeignKeyConstraintException>(() =>
                tx.Insert(new RegChildRow { Code = "BAD_FK", ParentId = 999U }));

            RegChildRow second = tx.Insert(new RegChildRow { Code = "NEXT", ParentId = 1U });
            Assert.Equal(2UL, second.Id);
        });
    }

    [Fact]
    public void ExecuteUpdateAndDelete_WhenFailingMidBatchAndCaught_RollBackPartialMutations()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<RegParentRow>()
            .RegisterTable<RegChildRow>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new RegParentRow { Id = 1U });
            _ = tx.Insert(new RegParentRow { Id = 2U });
            _ = tx.Insert(new RegChildRow { Code = "C1", ParentId = 1U });
            _ = tx.Insert(new RegChildRow { Code = "C2", ParentId = 2U });
        });

        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegChildRow> children = tx.Table<ulong, RegChildRow>();

            // ExecuteUpdate fails on 2nd row due to FK violation -> rolls back 1st row's update cleanly
            _ = Assert.Throws<ForeignKeyConstraintException>(() =>
                children.ExecuteUpdate(
                    static (in RegChildRow _) => true,
                    static (ref RegChildRow r) =>
                    {
                        if (r.Id == 1UL)
                        {
                            r.Code = "C1_TEMP";
                        }
                        else
                        {
                            r.ParentId = 999U;
                        }
                    }));

            Assert.True(children.TryFindByKey(1UL, out RegChildRow afterFailedUpdate));
            Assert.Equal("C1", afterFailedUpdate.Code);

            // Insert a Restrict principal + dependent, then fail ExecuteDelete mid-batch
            TableSet<uint, RegParentRow> parents = tx.Table<uint, RegParentRow>();
            _ = parents.Insert(new RegParentRow { Id = 3U });
            _ = Assert.Throws<ForeignKeyConstraintException>(() =>
                parents.ExecuteDelete(static (in RegParentRow p) => p.Id is 3U or 1U));

            Assert.True(parents.ContainsKey(3U));
            Assert.True(parents.ContainsKey(1U));
        });
    }
}
