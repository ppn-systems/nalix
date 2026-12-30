// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests;

public sealed class DatabaseContextTests
{
    [Fact]
    public void SaveChanges_WithSeedAndFluentQueries_ExecutesCrudAndBulkOperations()
    {
        using GameDbContext db = GameDbContext.Create(static b => b.UseVolatileMemory());

        Assert.True(db.Guilds.TryFind(1U, out EfGuild starter));
        Assert.Equal("STAR", starter.Tag);

        _ = db.SaveChanges(static scope =>
        {
            _ = scope.Guilds.Insert(new EfGuild { Id = 2U, Tag = "PRO", Name = "Pro Guild" });

            for (int i = 1; i <= 10; i++)
            {
                _ = scope.Players.Insert(new EfPlayer
                {
                    GuildId = (uint)(i <= 5 ? 1 : 2),
                    Level = i * 5,
                    Name = $"Player_{i}"
                });
            }
        });

        db.Read(static scope =>
        {
            int count = scope.Players
                .WhereRange(EfPlayer.IndexByLevel, 15, 45)
                .Where(static (in EfPlayer p) => p.GuildId == 2U)
                .Skip(1)
                .Take(2)
                .Count();

            Assert.Equal(2, count);

            Assert.True(scope.Guilds
                .WhereIndex(EfGuild.IndexByTag, "PRO")
                .TrySingle(out EfGuild pro));
            Assert.Equal("Pro Guild", pro.Name);
        });

        _ = db.SaveChanges(static scope =>
        {
            int updated = scope.Players.ExecuteUpdate(
                static (in EfPlayer p) => p.GuildId == 1U,
                static (ref EfPlayer p) => p.Level += 100);
            Assert.Equal(5, updated);

            int deleted = scope.Players.ExecuteDelete(static (in EfPlayer p) => p.GuildId == 2U && p.Level >= 45);
            Assert.Equal(2, deleted);
        });

        Assert.Equal(8, db.Players.Count);
    }

    [Fact]
    public async Task SaveChanges_WithCascadeAndRestrictForeignKeys_EnforcesReferentialIntegrity()
    {
        using TaskManager taskManager = new();
        using DatabaseDataSource ds = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.SyncMode = WalSyncMode.Disabled)
            .RegisterTable<uint, EfGuild>()
            .RegisterTable<ulong, EfPlayer>()
            .RegisterTable<ulong, EfItem>()
            .RegisterTable<uint, EfAuditOwner>()
            .Build();
        await using DatabasePartition partition = new(ds, taskManager);
        using GameDbContext db = new(ds, partition, ownsDataSource: false);

        _ = Assert.Throws<ForeignKeyConstraintException>(() =>
            db.Players.Add(new EfPlayer { GuildId = 999U, Level = 1, Name = "Orphan" }));

        _ = await db.SaveChangesAsync(static scope =>
        {
            _ = scope.Guilds.Insert(new EfGuild { Id = 10U, Tag = "G10", Name = "Guild 10" });
            _ = scope.Guilds.Insert(new EfGuild { Id = 20U, Tag = "G20", Name = "Guild 20" });

            EfPlayer p1 = scope.Players.Insert(new EfPlayer { GuildId = 10U, Level = 10, Name = "P1" });
            EfPlayer p2 = scope.Players.Insert(new EfPlayer { GuildId = 20U, Level = 20, Name = "P2" });

            _ = scope.Items.Insert(new EfItem { OwnerId = p1.Id, Sku = "SWORD_1" });
            _ = scope.Items.Insert(new EfItem { OwnerId = p1.Id, Sku = "SHIELD_1" });
            _ = scope.Items.Insert(new EfItem { OwnerId = p2.Id, Sku = "BOW_2" });

            _ = scope.Audits.Insert(new EfAuditOwner { Id = 1U, GuildId = 20U });
        });

        _ = Assert.Throws<ForeignKeyConstraintException>(() => db.Guilds.Remove(20U));
        Assert.True(db.Guilds.ContainsKey(20U));

        Assert.True(db.Guilds.Remove(10U));
        Assert.False(db.Guilds.ContainsKey(10U));
        Assert.Equal(1, db.Players.Count);
        Assert.Equal(1, db.Items.Count);

        _ = Assert.Throws<InvalidOperationException>(() =>
            db.SaveChanges(static scope =>
            {
                _ = scope.Audits.Delete(1U);
                _ = scope.Guilds.Delete(20U);
                throw new InvalidOperationException("Abort after cascade");
            }));

        Assert.True(db.Guilds.ContainsKey(20U));
        Assert.Equal(1, db.Players.Count);
        Assert.Equal(1, db.Items.Count);
    }

    [Fact]
    public void Create_WithGetterOnlyTablesAndModelCreatingMigration_InitializesAndSeedsTables()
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
}
