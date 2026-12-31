// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Subscriptions;

public sealed class SubscriptionInitialSnapshotRaceTests
{
    [Fact]
    public void Subscribe_WhenCommitIsQueuedButNotYetDispatched_DoesNotRedeliverRowsAlreadyInInitialSnapshot()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<uint, HardeningFaction>()
            .Build();

        List<(ulong Lsn, ChangeAction Action, uint Id)> events = [];
        IDisposable? late = null;
        Thread? writer = null;
        using ManualResetEventSlim committed = new(false);

        // While this callback runs, the dispatch gate is held, so the writer's commit below is queued
        // on the hub but cannot be dispatched yet. Subscribing at that moment sees the row in the
        // initial snapshot; the queued commit must not deliver it a second time.
        using IDisposable first = db.Subscriptions.Subscribe<HardeningFaction>((_, changes) =>
        {
            if (late is not null || changes[0].Row.Id != 1U)
            {
                return;
            }

            db.SetCommitObserver((_, _) => committed.Set());
            writer = new Thread(() => db.ExecuteTransaction(static tx =>
                tx.Insert(new HardeningFaction { Id = 2U, Name = "b" })));
            writer.Start();
            committed.Wait();
            db.SetCommitObserver(null);

            late = db.Subscriptions.Subscribe<HardeningFaction>(
                (lsn, changes) =>
                {
                    for (int i = 0; i < changes.Length; i++)
                    {
                        events.Add((lsn.Value, changes[i].Action, changes[i].Row.Id));
                    }
                },
                sendInitialSnapshot: true);
        });

        _ = db.ExecuteTransaction(static tx => tx.Insert(new HardeningFaction { Id = 1U, Name = "a" }));
        writer!.Join();

        _ = db.ExecuteTransaction(static tx => tx.Insert(new HardeningFaction { Id = 3U, Name = "c" }));
        late!.Dispose();

        Assert.Equal(
            [
                (2UL, ChangeAction.Insert, 1U),
                (2UL, ChangeAction.Insert, 2U),
                (3UL, ChangeAction.Insert, 3U),
            ],
            events);
    }
}
