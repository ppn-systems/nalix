// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Concurrency;
using Nalix.Database.Migrations;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests;

[Table("hardening_factions")]
public partial struct HardeningFaction
{
    [Key]
    public uint Id;

    public string Name;
}

[Table("hardening_nodes")]
public partial struct HardeningNode
{
    [Key]
    public uint Id;

    [Index]
    [ForeignKey(typeof(HardeningNode), OnDelete = ReferentialAction.Cascade)]
    public uint? ParentId;

    [ForeignKey(typeof(HardeningFaction), OnDelete = ReferentialAction.SetDefault)]
    public uint FactionId;

    public int? BonusScore;
}

[Table("wal_evo_accounts")]
public partial struct WalEvoAccountV1
{
    [Key]
    public uint Id;

    public int Coins;

    public string LegacyTag;
}

[Table("wal_evo_accounts")]
public partial struct WalEvoAccountV2
{
    [Key]
    public uint Id;

    public long Coins;

    [ColumnDefault(5)]
    public int? Tier;

    [ColumnDefault("member")]
    public string Rank;
}

public sealed class WalEvoMigration : IDatabaseMigration
{
    public string MigrationId => "20261230_002_WalEvoMigration";
    public string Description => "Upgrade migrated V2 accounts";

    public void Up(DatabaseTransaction transaction)
    {
        _ = transaction.Table<uint, WalEvoAccountV2>().ExecuteUpdate(
            static (in WalEvoAccountV2 a) => a.Rank == "member",
            static (ref WalEvoAccountV2 a) => a.Rank = "wal_migrated");
    }
}

[DatabaseContext]
public sealed partial class HardeningDbContext : DatabaseContext
{
    public DatabaseTable<uint, HardeningFaction> Factions { get; }
    public DatabaseTable<uint, HardeningNode> Nodes { get; }
    public DatabaseTable<uint, WalEvoAccountV2> Accounts { get; }

    protected override void OnModelCreating(DatabaseModelBuilder modelBuilder)
    {
        _ = modelBuilder.AddMigration<WalEvoMigration>();
        _ = modelBuilder.Seed(new HardeningFaction { Id = 0U, Name = "Neutral" });
        _ = modelBuilder.Seed(new HardeningFaction { Id = 1U, Name = "Order" });
    }
}

public sealed class ProductionHardeningTests
{
    [Fact]
    public void DatabaseContext_GetterOnlyProperties_AndOnModelCreatingMigration_WorkWithoutExplicitRegistration()
    {
        using HardeningDbContext db = HardeningDbContext.Create(static b => b.UseVolatileMemory());

        Assert.True(db.Factions.IsInitialized);
        Assert.Equal(2, db.Factions.Count);
        Assert.Equal(["20261230_002_WalEvoMigration"], db.GetAppliedMigrations());
        Assert.Empty(db.GetPendingMigrations());

        _ = db.SaveChanges(static scope =>
        {
            _ = scope.Transaction.Insert(new WalEvoAccountV2 { Id = 10U, Coins = 100L, Tier = 2, Rank = "member" });
        });

        db.Read(static scope =>
        {
            Assert.Equal(1, scope.Snapshot.Count<WalEvoAccountV2>());
            int matched = scope.Accounts
                .Where(100L, static (in WalEvoAccountV2 a, long minCoins) => a.Coins >= minCoins)
                .Count();
            Assert.Equal(1, matched);
        });
    }

    [Fact]
    public void WalOnly_SchemaEvolution_WithoutSnapshot_UpgradesUncheckpointedSegments()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource v1 = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<WalEvoAccountV1>()
            .Build())
        {
            _ = v1.ExecuteTransaction(static tx =>
            {
                _ = tx.Insert(new WalEvoAccountV1 { Id = 1U, Coins = 250, LegacyTag = "drop_me" });
                _ = tx.Insert(new WalEvoAccountV1 { Id = 2U, Coins = 500, LegacyTag = "drop_me_2" });
            });
        }

        using (DatabaseDataSource v2 = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<WalEvoAccountV2>()
            .AddMigration<WalEvoMigration>()
            .Build())
        {
            v2.Read(static snap =>
            {
                Assert.Equal(2, snap.Count<WalEvoAccountV2>());
                Assert.True(snap.TryFindByKey<uint, WalEvoAccountV2>(1U, out WalEvoAccountV2 a1));
                Assert.Equal(250L, a1.Coins);
                Assert.Equal(5, a1.Tier);
                Assert.Equal("wal_migrated", a1.Rank);
            });
        }
    }

    [Fact]
    public async Task PartitionGroupCommit_WhenFlushFails_RollsBackRamAndWalAndSkipsObserver()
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

        // Subsequent commit succeeds cleanly after flush failure recovery
        LogSequenceNumber okLsn = await partition.ExecuteAsync(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 4U, Name = "Recovered" });
        });
        Assert.Equal(2UL, okLsn.Value);
        Assert.Equal(1, observerCalls);
    }

    [Fact]
    public void ForeignKey_SetDefault_NullableFk_CyclicCascade_AndExecuteUpdatePkGuard_WorkCorrectly()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<HardeningFaction>()
            .RegisterTable<HardeningNode>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "Alpha" });
            _ = tx.Insert(new HardeningNode { Id = 10U, ParentId = null, FactionId = 1U, BonusScore = 42 });
            _ = tx.Insert(new HardeningNode { Id = 11U, ParentId = 10U, FactionId = 1U, BonusScore = null });
            // Self-referential node (insert principal first, then link ParentId -> Id)
            _ = tx.Insert(new HardeningNode { Id = 20U, ParentId = null, FactionId = 1U, BonusScore = 7 });
            _ = tx.Update(new HardeningNode { Id = 20U, ParentId = 20U, FactionId = 1U, BonusScore = 7 });
        });

        // SetDefault without explicit IsOptional=true resets FactionId to 0 without throwing
        _ = db.ExecuteTransaction(static tx =>
        {
            Assert.True(tx.Table<uint, HardeningFaction>().Delete(1U));
        });

        db.Read(static snap =>
        {
            Assert.True(snap.TryFindByKey<uint, HardeningNode>(10U, out HardeningNode n10));
            Assert.Equal(0U, n10.FactionId);
            Assert.Equal(42, n10.BonusScore);
        });

        // Self-referential Cascade delete terminates cleanly without exceeding MaxCascadeDepth
        _ = db.ExecuteTransaction(static tx =>
        {
            Assert.True(tx.Table<uint, HardeningNode>().Delete(20U));
        });
        Assert.Equal(2, db.Read(static s => s.Count<HardeningNode>()));

        // ExecuteUpdate modifying primary key throws and rolls back
        _ = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<uint, HardeningNode>().ExecuteUpdate(
                    static (in HardeningNode n) => n.Id == 10U,
                    static (ref HardeningNode n) => n.Id = 999U);
            }));

        Assert.True(db.Read(static s => s.TryFindByKey<uint, HardeningNode>(10U, out _)));
    }
}
