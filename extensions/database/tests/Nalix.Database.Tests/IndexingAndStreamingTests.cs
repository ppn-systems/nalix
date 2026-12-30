// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests;

[Table("arena_players")]
[Index(nameof(GuildId), nameof(Score), IsOrdered = true)]
public partial struct ArenaPlayer
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Name;

    public uint GuildId;

    [Index(IsOrdered = true)]
    public int Score;

    public ReadOnlyMemory<byte> Badge;
}

[Table("arena_players")]
public partial struct ArenaPlayerV2ChangedSchema
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Name;

    public long Score;
}

public sealed class IndexingAndStreamingTests
{
    [Fact]
    public void TypedHandles_OrderedRange_Composite_Scan_AndReadOnlyMemory_WorkZeroAlloc()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<ulong, ArenaPlayer>()
            .Build();

        Assert.Equal(WalSyncMode.Disabled, db.Options.SyncMode);

        byte[] badgeBytes = [1, 2, 3, 4];
        _ = db.ExecuteTransaction(badgeBytes, static (tx, badge) =>
        {
            TableSet<ulong, ArenaPlayer> players = tx.Table<ulong, ArenaPlayer>();
            for (int i = 1; i <= 20; i++)
            {
                _ = players.Insert(new ArenaPlayer
                {
                    Name = $"p_{i}",
                    GuildId = (uint)(i % 3),
                    Score = i * 10,
                    Badge = new ReadOnlyMemory<byte>(badge)
                });
            }
        });

        db.Read(static snap =>
        {
            Assert.True(snap.TryFindByUniqueIndex<ulong, ArenaPlayer, string>(ArenaPlayer.IndexByName, "p_7", out ArenaPlayer p7));
            Assert.Equal(70, p7.Score);
            Assert.Equal(4, p7.Badge.Length);

            int rangeSum = 0;
            foreach (ArenaPlayer row in snap.QueryRange<ulong, ArenaPlayer, int>(ArenaPlayer.IndexByScore, 50, 100, includeMin: true, includeMax: true))
            {
                rangeSum += row.Score;
            }

            Assert.Equal(50 + 60 + 70 + 80 + 90 + 100, rangeSum);

            int compositeCount = 0;
            foreach (ArenaPlayer row in snap.QueryRange<ulong, ArenaPlayer, (uint, int)>(
                ArenaPlayer.IndexByGuildIdAndScore,
                (1U, 0),
                (1U, int.MaxValue)))
            {
                Assert.Equal(1U, row.GuildId);
                compositeCount++;
            }

            Assert.Equal(7, compositeCount);

            Span<ArenaPlayer> top3 = new ArenaPlayer[3];
            int topWritten = snap.QueryTop<ulong, ArenaPlayer, int>(ArenaPlayer.IndexByScore, top3, descending: true);
            Assert.Equal(3, topWritten);
            Assert.Equal(200, top3[0].Score);
            Assert.Equal(190, top3[1].Score);
            Assert.Equal(180, top3[2].Score);

            int scanned = 0;
            foreach (ArenaPlayer _ in snap.Scan<ulong, ArenaPlayer>())
            {
                scanned++;
            }

            Assert.Equal(20, scanned);
        });
    }

    [Fact]
    public void StreamingSnapshot_MultiChunkAndRetentionPruning_RecoversExactStateAndRejectsSchemaMismatch()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.RetainedSnapshotCount = 2)
            .UseStorageDevice(device)
            .RegisterTable<ulong, ArenaPlayer>()
            .Build())
        {
            byte[] badge = new byte[64];
            Array.Fill(badge, (byte)0xAB);

            _ = db.ExecuteTransaction(badge, static (tx, b) =>
            {
                TableSet<ulong, ArenaPlayer> players = tx.Table<ulong, ArenaPlayer>();
                for (int i = 1; i <= 2500; i++)
                {
                    _ = players.Insert(new ArenaPlayer
                    {
                        Name = $"chunk_player_{i}",
                        GuildId = (uint)(i & 7),
                        Score = i,
                        Badge = b
                    });
                }
            });

            _ = db.CreateSnapshot(pruneWalSegments: true);

            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, ArenaPlayer>().Update(new ArenaPlayer
                {
                    Id = 1UL,
                    Name = "chunk_player_1",
                    GuildId = 99U,
                    Score = 999999,
                    Badge = new byte[] { 9, 8, 7 }
                });
            });
            _ = db.CreateSnapshot(pruneWalSegments: true);

            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, ArenaPlayer>().Delete(2500UL);
            });
            _ = db.CreateSnapshot(pruneWalSegments: true);
        }

        int snapshotFiles = 0;
        IReadOnlyList<string> files = device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].EndsWith(".dat", StringComparison.Ordinal))
            {
                snapshotFiles++;
            }
        }

        Assert.Equal(2, snapshotFiles);

        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, ArenaPlayer>()
            .Build())
        {
            recovered.Read(static snap =>
            {
                Assert.Equal(2499, snap.Count<ulong, ArenaPlayer>());
                Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(1UL, out ArenaPlayer first));
                Assert.Equal(999999, first.Score);
                Assert.Equal(99U, first.GuildId);
                Assert.False(snap.TryFindByKey<ulong, ArenaPlayer>(2500UL, out _));
            });
        }

        _ = Assert.Throws<DatabaseSchemaMismatchException>(() =>
        {
            using DatabaseDataSource mismatched = new DatabaseDataSourceBuilder()
                .UseStorageDevice(device)
                .RegisterTable<ulong, ArenaPlayerV2ChangedSchema>()
                .Build();
        });
    }

    [Fact]
    public async Task PartitionGroupCommit_WithFlushPerCommitAndConcurrentReaders_CompletesAllTransactions()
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
}
