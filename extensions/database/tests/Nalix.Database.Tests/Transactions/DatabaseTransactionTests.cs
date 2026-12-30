// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;

namespace Nalix.Database.Tests.Transactions;

[Table("tx_players", IsPublic = true)]
[Index(nameof(GuildId))]
public partial struct TxPlayer
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Name;

    public uint GuildId;
    public int Score;
}

[Table("tx_events", IsPublic = true, IsEphemeral = true)]
public partial struct TxEvent
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    public string Kind;
}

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
}
