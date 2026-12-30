// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Subscriptions;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests.Subscriptions;

public sealed class DatabaseSubscriptionManagerTests
{
    [Fact]
    public void Subscribe_WhenRowsEnterStayExitOrStayOutsideView_EmitsExactViewTransitions()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<EfGuild>()
            .RegisterTable<EfPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new EfGuild { Id = 1U, Tag = "G1", Name = "Guild1" });
        });

        List<(ulong Lsn, ChangeAction Action, ulong Id, int Level)> events = [];
        using IDisposable sub = db.Subscriptions.Subscribe<EfPlayer>(
            (lsn, changes) =>
            {
                for (int i = 0; i < changes.Length; i++)
                {
                    events.Add((lsn.Value, changes[i].Action, changes[i].Row.Id, changes[i].Row.Level));
                }
            },
            filter: static (in EfPlayer p) => p.Level >= 10);

        // Insert outside view (Level 5 -> no event) & inside view (Level 15 -> Insert)
        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new EfPlayer { GuildId = 1U, Level = 5, Name = "Low" });
            _ = tx.Insert(new EfPlayer { GuildId = 1U, Level = 15, Name = "High" });
        });

        Assert.Single(events);
        Assert.Equal((2UL, ChangeAction.Insert, 2UL, 15), events[0]);
        events.Clear();

        // Update Low 5->20 (enters view -> Insert), High 15->25 (stays -> Update)
        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Update(new EfPlayer { Id = 1UL, GuildId = 1U, Level = 20, Name = "Low" });
            _ = tx.Update(new EfPlayer { Id = 2UL, GuildId = 1U, Level = 25, Name = "High" });
        });

        Assert.Equal(2, events.Count);
        Assert.Equal((3UL, ChangeAction.Insert, 1UL, 20), events[0]);
        Assert.Equal((3UL, ChangeAction.Update, 2UL, 25), events[1]);
        events.Clear();

        // Update Low 20->3 (exits view -> Delete), Delete High -> Delete
        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Update(new EfPlayer { Id = 1UL, GuildId = 1U, Level = 3, Name = "Low" });
            _ = tx.Table<ulong, EfPlayer>().Delete(2UL);
        });

        Assert.Equal(2, events.Count);
        Assert.Equal((4UL, ChangeAction.Delete, 1UL, 20), events[0]);
        Assert.Equal((4UL, ChangeAction.Delete, 2UL, 25), events[1]);
    }

    [Fact]
    public void SubscribeByColumn_WhenTopicColumnChangesAndInitialSnapshotEnabled_RoutesO1TransitionsAndAllowsSafeReads()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<EfGuild>()
            .RegisterTable<EfPlayer>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new EfGuild { Id = 10U, Tag = "G10", Name = "Guild10" });
            _ = tx.Insert(new EfGuild { Id = 20U, Tag = "G20", Name = "Guild20" });
            _ = tx.Insert(new EfPlayer { GuildId = 10U, Level = 1, Name = "G10_Existing" });
            _ = tx.Insert(new EfPlayer { GuildId = 20U, Level = 1, Name = "G20_Existing" });
        });

        List<(ChangeAction Action, string Name)> g10Events = [];
        List<(ChangeAction Action, string Name)> g20Events = [];

        using IDisposable sub10 = db.Subscriptions.SubscribeByColumn<EfPlayer, uint>(
            static (in EfPlayer p) => p.GuildId,
            10U,
            (lsn, changes) =>
            {
                // Callback runs outside write lock so db.Read() must not deadlock
                _ = db.Read(static s => s.Count<EfPlayer>());
                for (int i = 0; i < changes.Length; i++)
                {
                    g10Events.Add((changes[i].Action, changes[i].Row.Name));
                }
            },
            sendInitialSnapshot: true);

        using IDisposable sub20 = db.Subscriptions.SubscribeByColumn<EfPlayer, uint>(
            static (in EfPlayer p) => p.GuildId,
            20U,
            (_, changes) =>
            {
                for (int i = 0; i < changes.Length; i++)
                {
                    g20Events.Add((changes[i].Action, changes[i].Row.Name));
                }
            },
            sendInitialSnapshot: false);

        Assert.Single(g10Events);
        Assert.Equal((ChangeAction.Insert, "G10_Existing"), g10Events[0]);
        Assert.Empty(g20Events);
        g10Events.Clear();

        // Move player 1 from Guild 10 -> Guild 20: G10 gets Delete, G20 gets Insert
        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Update(new EfPlayer { Id = 1UL, GuildId = 20U, Level = 5, Name = "G10_Existing" });
        });

        Assert.Single(g10Events);
        Assert.Equal((ChangeAction.Delete, "G10_Existing"), g10Events[0]);
        Assert.Single(g20Events);
        Assert.Equal((ChangeAction.Insert, "G10_Existing"), g20Events[0]);
    }

    [Fact]
    public void SubscribeBinary_WhenTransactionCommitsOrRollsBack_EmitsWireBatchOnlyOnCommit()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<EfGuild>()
            .Build();

        byte[]? capturedWire = null;
        using IDisposable sub = db.Subscriptions.SubscribeBinary<EfGuild>((_, payload) =>
        {
            capturedWire = payload.ToArray();
        });

        _ = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteTransaction(static tx =>
            {
                _ = tx.Insert(new EfGuild { Id = 1U, Tag = "NO", Name = "RolledBack" });
                throw new InvalidOperationException("Abort");
            }));

        Assert.Null(capturedWire);

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new EfGuild { Id = 2U, Tag = "OK", Name = "Committed" });
        });

        Assert.NotNull(capturedWire);
        DataReader reader = new(capturedWire);
        Assert.True(ChangeBatchFormat.TryReadEntrySpan(
            ref reader,
            capturedWire,
            out TableId tableId,
            out ChangeAction action,
            out ReadOnlySpan<byte> rowBytes));

        Assert.Equal(EfGuild.Schema.Id, tableId);
        Assert.Equal(ChangeAction.Insert, action);
        DataReader rowReader = new(rowBytes);
        EfGuild decoded = EfGuild.Read(ref rowReader);
        Assert.Equal("Committed", decoded.Name);
    }
}
