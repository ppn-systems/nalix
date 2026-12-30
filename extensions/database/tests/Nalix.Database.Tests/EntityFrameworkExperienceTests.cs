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

[Table("ef_guilds")]
public partial struct EfGuild
{
    [Key]
    public uint Id;

    [Index(IsUnique = true)]
    public string Tag;

    public string Name;
}

[Table("ef_players")]
public partial struct EfPlayer
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index]
    [ForeignKey(typeof(EfGuild), OnDelete = ReferentialAction.Cascade)]
    public uint GuildId;

    [Index(IsOrdered = true)]
    public int Level;

    public string Name;
}

[Table("ef_items")]
public partial struct EfItem
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index]
    [ForeignKey(typeof(EfPlayer), OnDelete = ReferentialAction.Cascade)]
    public ulong OwnerId;

    public string Sku;
}

[Table("ef_audit")]
public partial struct EfAuditOwner
{
    [Key]
    public uint Id;

    [ForeignKey(typeof(EfGuild), OnDelete = ReferentialAction.Restrict)]
    public uint GuildId;
}

[DatabaseContext]
public sealed partial class GameDbContext : DatabaseContext
{
    public DatabaseTable<uint, EfGuild> Guilds => this.Set<uint, EfGuild>();
    public DatabaseTable<ulong, EfPlayer> Players => this.Set<ulong, EfPlayer>();
    public DatabaseTable<ulong, EfItem> Items => this.Set<ulong, EfItem>();
    public DatabaseTable<uint, EfAuditOwner> Audits => this.Set<uint, EfAuditOwner>();

    protected override void OnModelCreating(DatabaseModelBuilder modelBuilder)
    {
        _ = modelBuilder.Seed<uint, EfGuild>(new EfGuild
        {
            Id = 1U,
            Tag = "STAR",
            Name = "Starter Guild"
        });
    }
}

[Table("evo_users")]
public partial struct EvoUserV1
{
    [Key]
    public uint Id;
    public int Score;
    public string LegacyNote;
}

[Table("evo_users")]
public partial struct EvoUserV2
{
    [Key]
    public uint Id;

    // Widened from int -> long
    public long Score;

    // Newly added column with [ColumnDefault]
    [ColumnDefault(99)]
    public int VipRank;

    [ColumnDefault("starter")]
    public string Title;
}

public sealed class SeedDefaultVipMigration : IDatabaseMigration
{
    public string MigrationId => "20261230_001_SeedDefaultTitle";
    public string Description => "Ensure all V2 users have a non-empty title";

    public void Up(DatabaseTransaction transaction)
    {
        _ = transaction.Table<uint, EvoUserV2>().ExecuteUpdate(
            static (in EvoUserV2 u) => string.IsNullOrEmpty(u.Title),
            static (ref EvoUserV2 u) => u.Title = "migrated");
    }
}

public sealed class EntityFrameworkExperienceTests
{
    [Fact]
    public void DatabaseContext_Seed_FluentQueries_AndBulkOperations_WorkEndToEnd()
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
    public async Task ForeignKey_CascadeAndRestrict_AndRollback_AreTransactional()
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

        // Inserting child without principal throws ForeignKeyConstraintException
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

        // Restrict blocks deleting Guild 20 while Audit references it
        _ = Assert.Throws<ForeignKeyConstraintException>(() => db.Guilds.Remove(20U));
        Assert.True(db.Guilds.ContainsKey(20U));

        // Multi-level Cascade: deleting Guild 10 deletes P1 and both of P1's Items
        Assert.True(db.Guilds.Remove(10U));
        Assert.False(db.Guilds.ContainsKey(10U));
        Assert.Equal(1, db.Players.Count);
        Assert.Equal(1, db.Items.Count);

        // Mid-transaction failure rolls back cascaded deletes too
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
    public void SchemaEvolution_AndLz4CompressedSnapshot_AndMigrations_UpgradeCleanly()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource v1 = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<uint, EvoUserV1>()
            .Build())
        {
            _ = v1.ExecuteTransaction(static tx =>
            {
                TableSet<uint, EvoUserV1> users = tx.Table<uint, EvoUserV1>();
                for (uint i = 1U; i <= 300U; i++)
                {
                    _ = users.Insert(new EvoUserV1
                    {
                        Id = i,
                        Score = (int)(i * 10U),
                        LegacyNote = "repeated_compressible_note_payload"
                    });
                }
            });

            _ = v1.CreateSnapshot(pruneWalSegments: true);
        }

        using (DatabaseDataSource v2 = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<uint, EvoUserV2>()
            .AddMigration<SeedDefaultVipMigration>()
            .Build())
        {
            Assert.Equal(["20261230_001_SeedDefaultTitle"], v2.GetAppliedMigrations());
            Assert.Empty(v2.GetPendingMigrations());

            // Calling Migrate() again is completely idempotent
            Assert.Equal(0, v2.Migrate());

            v2.Read(static snap =>
            {
                Assert.Equal(300, snap.Count<uint, EvoUserV2>());
                Assert.True(snap.TryFindByKey<uint, EvoUserV2>(42U, out EvoUserV2 u42));
                Assert.Equal(420L, u42.Score);
                Assert.Equal(99, u42.VipRank);
                Assert.Equal("starter", u42.Title);
            });
        }
    }
}
