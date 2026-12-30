// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Migrations;

public sealed class DatabaseMigrationTests
{
    [Fact]
    public void Build_WithCompressedSnapshotSchemaEvolutionAndMigration_UpgradesRowsCleanly()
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

    [Fact]
    public void Build_WithUncheckpointedEvolvedWalSegments_UpgradesAndMigratesRows()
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
}
