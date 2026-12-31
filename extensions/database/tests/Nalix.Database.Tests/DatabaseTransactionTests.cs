// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

public sealed class DatabaseTransactionTests
{
    [Fact]
    public void ExecuteTransaction_WithAutoIncrementAndIndexes_SupportsZeroBoxingQueries()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, TxPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, TxPlayer> players = tx.Table<ulong, TxPlayer>();
            TxPlayer p1 = players.Insert(new TxPlayer { Name = "alice", GuildId = 10U, Score = 10 });
            TxPlayer p2 = players.Insert(new TxPlayer { Name = "bob", GuildId = 10U, Score = 20 });

            Assert.Equal(1UL, p1.Id);
            Assert.Equal(2UL, p2.Id);
        });

        _ = Assert.Throws<DuplicateKeyException>(() =>
            db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, TxPlayer>().Insert(new TxPlayer { Name = "alice", GuildId = 20U, Score = 99 });
            }));

        db.Read(static snap =>
        {
            Assert.Equal(2, snap.Count<ulong, TxPlayer>());
            Assert.True(snap.TryFindByKey<ulong, TxPlayer>(1UL, out TxPlayer alice));
            Assert.Equal(10, alice.Score);

            Assert.True(snap.TryFindByUniqueIndex<ulong, TxPlayer, string>("tx_players_Name_idx", "bob", out TxPlayer bob));
            Assert.Equal(2UL, bob.Id);

            TxPlayer[] guildMembers = new TxPlayer[4];
            int count = snap.QueryByIndex<ulong, TxPlayer, uint>("tx_players_GuildId_idx", 10U, guildMembers);
            Assert.Equal(2, count);
        });
    }

    [Fact]
    public void ExecuteTransaction_WhenExceptionThrownMidTransaction_RollsBackAllMutationsAndAutoIncrement()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, TxPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, TxPlayer>().Insert(new TxPlayer { Name = "alice", GuildId = 1U, Score = 10 });
        });

        _ = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, TxPlayer> players = tx.Table<ulong, TxPlayer>();
                _ = players.Insert(new TxPlayer { Name = "bob", GuildId = 1U, Score = 50 });
                _ = players.Update(new TxPlayer { Id = 1UL, Name = "alice-updated", GuildId = 2U, Score = 999 });
                throw new InvalidOperationException("Simulated failure");
            }));

        Assert.Equal(1L, db.RolledBackTransactionCount);

        db.Read(static snap =>
        {
            Assert.Equal(1, snap.Count<ulong, TxPlayer>());
            Assert.True(snap.TryFindByKey<ulong, TxPlayer>(1UL, out TxPlayer alice));
            Assert.Equal("alice", alice.Name);
            Assert.Equal(10, alice.Score);
            Assert.False(snap.TryFindByUniqueIndex<ulong, TxPlayer, string>("tx_players_Name_idx", "alice-updated", out _));
        });

        _ = db.ExecuteTransaction(static tx =>
        {
            TxPlayer charlie = tx.Table<ulong, TxPlayer>().Insert(new TxPlayer { Name = "charlie", GuildId = 1U, Score = 30 });
            Assert.Equal(2UL, charlie.Id);
        });
    }

    [Fact]
    public void ExecuteTransaction_WithEphemeralTable_ClearsRowsAfterCommit()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, TxEvent>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, TxEvent>().Insert(new TxEvent { Kind = "LevelUp" });
        });

        db.Read(static snap => Assert.Equal(0, snap.Count<ulong, TxEvent>()));
    }

    [Fact]
    public void ExecuteTransaction_WithSetDefaultCyclicCascadeAndPkGuard_PreservesInvariants()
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
            _ = tx.Insert(new HardeningNode { Id = 20U, ParentId = null, FactionId = 1U, BonusScore = 7 });
            _ = tx.Update(new HardeningNode { Id = 20U, ParentId = 20U, FactionId = 1U, BonusScore = 7 });
        });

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

        _ = db.ExecuteTransaction(static tx =>
        {
            Assert.True(tx.Table<uint, HardeningNode>().Delete(20U));
        });
        Assert.Equal(2, db.Read(static s => s.Count<HardeningNode>()));

        _ = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<uint, HardeningNode>().ExecuteUpdate(
                    static (in HardeningNode n) => n.Id == 10U,
                    static (ref HardeningNode n) => n.Id = 999U);
            }));

        Assert.True(db.Read(static s => s.TryFindByKey<uint, HardeningNode>(10U, out _)));
    }

    [Fact]
    public void Insert_WhenConstraintFailsAndIsCaught_DoesNotConsumeAutoIncrementId()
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
    public void ExecuteDelete_WhenEarlierMatchCascadesToLaterMatchInSameTable_CountsEveryMatchedRow()
    {
        using DatabaseDataSource db = CreateNodeChain();

        int deleted = db.ExecuteTransaction(static tx =>
            tx.Table<uint, HardeningNode>().ExecuteDelete(static (in HardeningNode _) => true), out _);

        Assert.Equal(3, deleted);
        Assert.Equal(0, db.Read(static s => s.Count<HardeningNode>()));

        using DatabaseDataSource statefulDb = CreateNodeChain();
        int statefulDeleted = statefulDb.ExecuteTransaction(static tx =>
            tx.Table<uint, HardeningNode>().ExecuteDelete(
                10U,
                static (in HardeningNode n, uint minId) => n.Id >= minId), out _);

        Assert.Equal(3, statefulDeleted);
        Assert.Equal(0, statefulDb.Read(static s => s.Count<HardeningNode>()));
    }

    [Fact]
    public void ExecuteDeleteByIndex_WhenEarlierMatchCascadesToLaterMatch_CountsEveryMatchedRowButNotOtherCascades()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<HardeningFaction>()
            .RegisterTable<HardeningNode>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "Alpha" });
            _ = tx.Insert(new HardeningNode { Id = 20U, ParentId = null, FactionId = 1U });
            _ = tx.Update(new HardeningNode { Id = 20U, ParentId = 20U, FactionId = 1U });
            _ = tx.Insert(new HardeningNode { Id = 21U, ParentId = 20U, FactionId = 1U });
            _ = tx.Insert(new HardeningNode { Id = 22U, ParentId = 21U, FactionId = 1U });
            _ = tx.Insert(new HardeningNode { Id = 30U, ParentId = null, FactionId = 1U });
        });

        // Nodes 20 and 21 match ParentId == 20; node 22 is removed only through the cascade from 21.
        int deleted = db.ExecuteTransaction(static tx =>
            tx.Table<uint, HardeningNode>().ExecuteDeleteByIndex(HardeningNode.IndexByParentId, (uint?)20U), out _);

        Assert.Equal(2, deleted);
        Assert.Equal(1, db.Read(static s => s.Count<HardeningNode>()));
        Assert.True(db.Read(static s => s.TryFindByKey<uint, HardeningNode>(30U, out _)));
    }

    private static DatabaseDataSource CreateNodeChain()
    {
        DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<HardeningFaction>()
            .RegisterTable<HardeningNode>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "Alpha" });
            _ = tx.Insert(new HardeningNode { Id = 10U, ParentId = null, FactionId = 1U });
            _ = tx.Insert(new HardeningNode { Id = 11U, ParentId = 10U, FactionId = 1U });
            _ = tx.Insert(new HardeningNode { Id = 12U, ParentId = 11U, FactionId = 1U });
        });

        return db;
    }
}
