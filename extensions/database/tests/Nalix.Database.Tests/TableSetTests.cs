// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Options;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

public sealed class TableSetTests
{
    [Fact]
    public void Query_WithTypedIndexHandlesAndOrderedRanges_ReturnsMatchingRows()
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
            foreach (ArenaPlayer row in snap.QueryRange<ulong, ArenaPlayer, int>(
                ArenaPlayer.IndexByScore,
                50,
                100,
                includeMin: true,
                includeMax: true))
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
    public void QueryRange_WithUnicodeAndCultureSensitiveStrings_OrdersOrdinally()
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
    public void ExecuteUpdate_WhenFailingMidBatchAndCaught_RollsBackPartialMutations()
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

            TableSet<uint, RegParentRow> parents = tx.Table<uint, RegParentRow>();
            _ = parents.Insert(new RegParentRow { Id = 3U });
            _ = Assert.Throws<ForeignKeyConstraintException>(() =>
                parents.ExecuteDelete(static (in RegParentRow p) => p.Id is 3U or 1U));

            Assert.True(parents.ContainsKey(3U));
            Assert.True(parents.ContainsKey(1U));
        });
    }
}
