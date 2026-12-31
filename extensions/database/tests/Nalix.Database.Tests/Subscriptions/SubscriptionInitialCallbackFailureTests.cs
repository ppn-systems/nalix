// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Subscriptions;

public sealed class SubscriptionInitialCallbackFailureTests
{
    [Fact]
    public void Subscribe_WhenInitialSnapshotCallbackThrows_DoesNotLeaveSubscriptionRegistered()
    {
        using DatabaseDataSource db = CreateSeededDatabase();

        int calls = 0;
        _ = Assert.Throws<InvalidOperationException>(() => db.Subscriptions.Subscribe<HardeningFaction>((_, _) =>
        {
            calls++;
            throw new InvalidOperationException("boom");
        }, sendInitialSnapshot: true));

        AssertNoLeak(db, ref calls);
    }

    [Fact]
    public void Subscribe_WhenFilterThrowsDuringInitialSnapshot_DoesNotLeaveSubscriptionRegistered()
    {
        using DatabaseDataSource db = CreateSeededDatabase();

        int calls = 0;
        _ = Assert.Throws<InvalidOperationException>(() => db.Subscriptions.Subscribe<HardeningFaction>(
            (_, _) => calls++,
            filter: static (in HardeningFaction _) => throw new InvalidOperationException("boom"),
            sendInitialSnapshot: true));

        Assert.False(db.Subscriptions.HasActiveSubscriptions);
        _ = db.ExecuteTransaction(static tx => tx.Insert(new HardeningFaction { Id = 2U, Name = "a" }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void SubscribeStateful_WhenInitialSnapshotCallbackThrows_DoesNotLeaveSubscriptionRegistered()
    {
        using DatabaseDataSource db = CreateSeededDatabase();

        int calls = 0;
        _ = Assert.Throws<InvalidOperationException>(() => db.Subscriptions.Subscribe<HardeningFaction, int>(
            0,
            static (in HardeningFaction _, int _) => true,
            (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("boom");
            },
            sendInitialSnapshot: true));

        AssertNoLeak(db, ref calls);
    }

    [Fact]
    public void SubscribeByColumn_WhenInitialSnapshotCallbackThrows_DoesNotLeaveSubscriptionRegistered()
    {
        using DatabaseDataSource db = CreateSeededDatabase();

        int calls = 0;
        _ = Assert.Throws<InvalidOperationException>(() => db.Subscriptions.SubscribeByColumn<HardeningFaction, string>(
            static (in HardeningFaction f) => f.Name,
            "a",
            (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("boom");
            },
            sendInitialSnapshot: true));

        AssertNoLeak(db, ref calls);
    }

    [Fact]
    public void SubscribeBinary_WhenInitialSnapshotCallbackThrows_DoesNotLeaveSubscriptionRegistered()
    {
        using DatabaseDataSource db = CreateSeededDatabase();

        int calls = 0;
        _ = Assert.Throws<InvalidOperationException>(() => db.Subscriptions.SubscribeBinary<HardeningFaction>((_, _) =>
        {
            calls++;
            throw new InvalidOperationException("boom");
        }, sendInitialSnapshot: true));

        AssertNoLeak(db, ref calls);
    }

    private static DatabaseDataSource CreateSeededDatabase()
    {
        DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<uint, HardeningFaction>()
            .Build();
        _ = db.ExecuteTransaction(static tx => tx.Insert(new HardeningFaction { Id = 1U, Name = "a" }));
        return db;
    }

    private static void AssertNoLeak(DatabaseDataSource db, ref int calls)
    {
        Assert.Equal(1, calls);
        Assert.False(db.Subscriptions.HasActiveSubscriptions);

        _ = db.ExecuteTransaction(static tx => tx.Insert(new HardeningFaction { Id = 2U, Name = "a" }));

        Assert.Equal(1, calls);
    }
}
