// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

public sealed class DatabaseDataSourceFuzzTests
{
    [Theory]
    [InlineData(1001)]
    [InlineData(2002)]
    [InlineData(3003)]
    [InlineData(4004)]
    [InlineData(5005)]
    public void Fuzz_WithMultiSeedCrudRollbacksSnapshotsTieredEvictionAndCrashes_MatchesOracle(int seed)
    {
        Random rng = new(seed);
        using InMemoryStorageDevice device = new();
        Dictionary<ulong, ArenaPlayer> oracle = new();
        Dictionary<string, ulong> uniqueNames = new(StringComparer.Ordinal);
        ulong nextAutoId = 1UL;

        DatabaseDataSource db = OpenFuzzDataSource(device);
        try
        {
            for (int step = 0; step < 350; step++)
            {
                int op = rng.Next(100);
                if (op < 35)
                {
                    // Insert with occasional duplicate unique name rollback
                    string name = rng.Next(10) == 0 && uniqueNames.Count > 0
                        ? GetRandomName(uniqueNames, rng)
                        : $"fuzz_{seed}_{step}_{rng.Next(10000)}";
                    uint guildId = (uint)rng.Next(1, 5);
                    int score = rng.Next(0, 500);

                    if (uniqueNames.ContainsKey(name))
                    {
                        _ = Assert.Throws<DuplicateKeyException>(() =>
                            db.ExecuteTransaction((name, guildId, score), static (tx, s) =>
                            {
                                _ = tx.Table<ulong, ArenaPlayer>().Insert(new ArenaPlayer
                                {
                                    Name = s.name,
                                    GuildId = s.guildId,
                                    Score = s.score,
                                    Badge = new byte[] { 1, 2 }
                                });
                            }));
                    }
                    else
                    {
                        ArenaPlayer inserted = default;
                        _ = db.ExecuteTransaction((name, guildId, score), (tx, s) =>
                        {
                            inserted = tx.Table<ulong, ArenaPlayer>().Insert(new ArenaPlayer
                            {
                                Name = s.name,
                                GuildId = s.guildId,
                                Score = s.score,
                                Badge = new byte[] { 1, 2 }
                            });
                            _ = tx.Insert(new RegTieredLogRow { Payload = $"log_{s.name}" });
                        });

                        Assert.Equal(nextAutoId, inserted.Id);
                        nextAutoId++;
                        oracle[inserted.Id] = inserted;
                        uniqueNames[name] = inserted.Id;
                    }
                }
                else if (op < 55 && oracle.Count > 0)
                {
                    // Update existing row
                    ulong id = GetRandomKey(oracle, rng);
                    ArenaPlayer updated = oracle[id];
                    updated.GuildId = (uint)rng.Next(1, 5);
                    updated.Score = rng.Next(0, 500);

                    _ = db.ExecuteTransaction(updated, static (tx, row) =>
                    {
                        Assert.True(tx.Table<ulong, ArenaPlayer>().Update(in row));
                    });

                    oracle[id] = updated;
                }
                else if (op < 70 && oracle.Count > 0)
                {
                    // Delete existing row
                    ulong id = GetRandomKey(oracle, rng);
                    ArenaPlayer existing = oracle[id];

                    _ = db.ExecuteTransaction(id, static (tx, targetId) =>
                    {
                        Assert.True(tx.Table<ulong, ArenaPlayer>().Delete(targetId));
                    });

                    _ = oracle.Remove(id);
                    _ = uniqueNames.Remove(existing.Name);
                }
                else if (op < 80)
                {
                    // Intentional mid-transaction abort must roll back all mutations
                    ulong beforeId = nextAutoId;
                    int beforeCount = oracle.Count;
                    _ = Assert.Throws<InvalidOperationException>(() =>
                        db.ExecuteTransaction(step, static (tx, s) =>
                        {
                            _ = tx.Table<ulong, ArenaPlayer>().Insert(new ArenaPlayer
                            {
                                Name = $"aborted_{s}",
                                GuildId = 9U,
                                Score = s,
                                Badge = ReadOnlyMemory<byte>.Empty
                            });
                            throw new InvalidOperationException("Planned fuzz abort");
                        }));
                    Assert.Equal(beforeId, nextAutoId);
                    Assert.Equal(beforeCount, db.Read(static s => s.Count<ArenaPlayer>()));
                }
                else if (op < 88)
                {
                    _ = db.CreateSnapshot(pruneWalSegments: rng.Next(2) == 0);
                }
                else if (op < 94)
                {
                    _ = db.EvictColdPages(0L);
                }
                else
                {
                    // Simulate torn write crash & full restart from disk/device
                    device.ArmTornWrite(persistByteCount: 15);
                    _ = Assert.Throws<IOException>(() =>
                        db.ExecuteTransaction(step, static (tx, s) =>
                        {
                            _ = tx.Table<ulong, ArenaPlayer>().Insert(new ArenaPlayer
                            {
                                Name = $"torn_{s}",
                                GuildId = 1U,
                                Score = s,
                                Badge = ReadOnlyMemory<byte>.Empty
                            });
                        }));

                    db.Dispose();
                    db = OpenFuzzDataSource(device);
                }

                if ((step % 25) == 0)
                {
                    AssertMatchesOracle(db, oracle);
                }
            }

            AssertMatchesOracle(db, oracle);
        }
        finally
        {
            db.Dispose();
        }
    }

    private static DatabaseDataSource OpenFuzzDataSource(InMemoryStorageDevice device)
        => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static opts =>
            {
                opts.MaxWalSegmentBytes = 4096L;
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = 4096L;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.CheckpointOnDispose = false;
            })
            .RegisterTable<ArenaPlayer>()
            .RegisterTable<RegTieredLogRow>()
            .Build();

    private static void AssertMatchesOracle(DatabaseDataSource db, Dictionary<ulong, ArenaPlayer> oracle)
    {
        _ = db.Read(oracle, static (snap, expected) =>
        {
            Assert.Equal(expected.Count, snap.Count<ArenaPlayer>());
            foreach (KeyValuePair<ulong, ArenaPlayer> kv in expected)
            {
                Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(kv.Key, out ArenaPlayer actual));
                Assert.Equal(kv.Value.Name, actual.Name);
                Assert.Equal(kv.Value.GuildId, actual.GuildId);
                Assert.Equal(kv.Value.Score, actual.Score);

                Assert.True(snap.TryFindByUniqueIndex<ulong, ArenaPlayer, string>(
                    ArenaPlayer.IndexByName,
                    kv.Value.Name,
                    out ArenaPlayer byName));
                Assert.Equal(kv.Key, byName.Id);
            }

            int expectedRangeCount = 0;
            foreach (KeyValuePair<ulong, ArenaPlayer> kv in expected)
            {
                if (kv.Value.Score is >= 100 and <= 300)
                {
                    expectedRangeCount++;
                }
            }

            int actualRangeCount = 0;
            foreach (ArenaPlayer _ in snap.QueryRange<ulong, ArenaPlayer, int>(
                ArenaPlayer.IndexByScore,
                100,
                300,
                includeMin: true,
                includeMax: true))
            {
                actualRangeCount++;
            }

            Assert.Equal(expectedRangeCount, actualRangeCount);
            return 0;
        });
    }

    private static ulong GetRandomKey(Dictionary<ulong, ArenaPlayer> oracle, Random rng)
    {
        int target = rng.Next(oracle.Count);
        int i = 0;
        foreach (ulong key in oracle.Keys)
        {
            if (i++ == target)
            {
                return key;
            }
        }

        throw new InvalidOperationException("Oracle empty.");
    }

    private static string GetRandomName(Dictionary<string, ulong> uniqueNames, Random rng)
    {
        int target = rng.Next(uniqueNames.Count);
        int i = 0;
        foreach (string name in uniqueNames.Keys)
        {
            if (i++ == target)
            {
                return name;
            }
        }

        throw new InvalidOperationException("Unique names empty.");
    }
}
