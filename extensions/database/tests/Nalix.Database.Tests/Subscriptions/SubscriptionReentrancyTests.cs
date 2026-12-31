// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Subscriptions;

public sealed class SubscriptionReentrancyTests
{
    [Fact]
    public void Subscribe_WhenCallbackCommitsToSameTable_DeliversNestedCommitAfterOuterBatchWithItsOwnLsn()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<uint, HardeningFaction>()
            .Build();

        List<(ulong Lsn, ChangeAction Action, uint Id, string? Name)> events = [];
        int depth = 0;
        int maxDepth = 0;
        bool wrote = false;
        using IDisposable sub = db.Subscriptions.Subscribe<HardeningFaction>((lsn, changes) =>
        {
            depth++;
            maxDepth = Math.Max(maxDepth, depth);
            try
            {
                for (int i = 0; i < changes.Length; i++)
                {
                    events.Add((lsn.Value, changes[i].Action, changes[i].Row.Id, changes[i].Row.Name));
                    if (!wrote && changes[i].Action == ChangeAction.Insert)
                    {
                        wrote = true;
                        _ = db.ExecuteTransaction(static tx =>
                            tx.Update(new HardeningFaction { Id = 1U, Name = "done" }));
                    }
                }
            }
            finally
            {
                depth--;
            }
        });

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "a" });
            _ = tx.Insert(new HardeningFaction { Id = 2U, Name = "b" });
        });

        Assert.Equal(
            [
                (1UL, ChangeAction.Insert, 1U, "a"),
                (1UL, ChangeAction.Insert, 2U, "b"),
                (2UL, ChangeAction.Update, 1U, "done"),
            ],
            events);
        Assert.Equal(1, maxDepth);
    }
}
