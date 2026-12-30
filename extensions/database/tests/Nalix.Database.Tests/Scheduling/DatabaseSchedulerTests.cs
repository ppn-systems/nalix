// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.Serialization;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Database.Scheduling;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests.Scheduling;

public sealed class DatabaseSchedulerTests
{
    [Fact]
    public void DispatchDueJobs_WithTransactionalOneShotAndRecurringJobs_ExecutesPersistsAndRecovers()
    {
        using InMemoryStorageDevice device = new();
        SteppingTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        ulong oneShotId = 0UL;
        ulong recurringId = 0UL;

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .UseTimeProvider(clock)
            .RegisterTable<EfGuild>()
            .Build())
        {
            _ = db.ExecuteTransaction(clock.GetUtcNow(), (tx, now) =>
            {
                oneShotId = tx.ScheduleOnce("grant_guild", now.AddSeconds(5));
                recurringId = tx.ScheduleRecurring("tick_guild", TimeSpan.FromSeconds(10));
            });

            Assert.Equal(2, db.Scheduler.PendingCount);
            db.Scheduler.RegisterHandler("grant_guild", new ScheduledJobHandler(static (tx, _) =>
            {
                EfGuild inserted = tx.Insert(new EfGuild { Id = 1U, Tag = "ONCE", Name = "OneShot" });
                Assert.Equal(1U, inserted.Id);
            }));
            db.Scheduler.RegisterHandler("tick_guild", new ScheduledJobHandler(static (tx, _) =>
                tx.Upsert(new EfGuild { Id = 2U, Tag = "TICK", Name = "Recurring" })));

            Assert.Equal(0, db.Scheduler.DispatchDueJobs());

            clock.AdvanceMilliseconds(5_000);
            Assert.Equal(1, db.Scheduler.DispatchDueJobs());
            Assert.False(db.Scheduler.TryGetJob(oneShotId, out _));
            Assert.Equal(1, db.Scheduler.PendingCount);
            Assert.True(db.Read(static s => s.TryFindByKey<uint, EfGuild>(1U, out _)));
        }

        // Restart from disk/WAL and advance clock -> recurring job still fires
        clock.AdvanceMilliseconds(5_000);
        using (DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .UseTimeProvider(clock)
            .RegisterTable<EfGuild>()
            .Build())
        {
            Assert.True(reopened.Scheduler.TryGetJob(recurringId, out _));
            reopened.Scheduler.RegisterHandler("tick_guild", new ScheduledJobHandler(static (tx, _) =>
                tx.Upsert(new EfGuild { Id = 2U, Tag = "TICK", Name = "Recurring" })));

            Assert.Equal(1, reopened.Scheduler.DispatchDueJobs());
            Assert.True(reopened.Read(static s => s.TryFindByKey<uint, EfGuild>(2U, out _)));
            Assert.Equal(1, reopened.Scheduler.PendingCount);
        }
    }

    [Fact]
    public void DispatchDueJobs_WhenHandlerThrows_RollsBackMutationsAndRetriesWithBackoff()
    {
        SteppingTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .UseTimeProvider(clock)
            .RegisterTable<EfGuild>()
            .Build();

        int attempts = 0;
        db.Scheduler.RegisterHandler("flaky", new ScheduledJobHandler((tx, _) =>
        {
            EfGuild inserted = tx.Insert(new EfGuild { Id = 10U, Tag = "FLK", Name = "ShouldRollback" });
            Assert.Equal(10U, inserted.Id);
            attempts++;
            if (attempts == 1)
            {
                throw new InvalidOperationException("Transient failure");
            }
        }));

        ulong jobId = db.Scheduler.ScheduleOnce("flaky", TimeSpan.Zero, maxRetries: 2);
        Assert.Equal(1, db.Scheduler.DispatchDueJobs());
        Assert.False(db.Read(static s => s.TryFindByKey<uint, EfGuild>(10U, out _)));
        Assert.True(db.Scheduler.TryGetJob(jobId, out ScheduledJobRow retryRow));
        Assert.Equal(1, retryRow.RetryCount);

        clock.AdvanceMilliseconds(300);
        Assert.Equal(1, db.Scheduler.DispatchDueJobs());
        Assert.True(db.Read(static s => s.TryFindByKey<uint, EfGuild>(10U, out _)));
        Assert.Equal(0, db.Scheduler.PendingCount);
    }

    [Fact]
    public async Task ExecuteAsync_WithPartitionRecurringScheduler_DispatchesTypedPayloadJobs()
    {
        FormatterProvider.RegisterAllFormatters<ScheduledPayload>();
        using TaskManager taskManager = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.Disabled;
                opts.SchedulerTickIntervalMs = 20;
            })
            .RegisterTable<EfGuild>()
            .Build();

        using ManualResetEventSlim completed = new(false);
        db.Scheduler.RegisterHandler<ScheduledPayload>("typed_bonus", (tx, payload) =>
        {
            _ = tx.Insert(new EfGuild
            {
                Id = payload.GuildId,
                Tag = "PAY",
                Name = $"Bonus_{payload.Bonus}"
            });
            completed.Set();
        });

        _ = db.Scheduler.ScheduleOnce("typed_bonus", TimeSpan.Zero, new ScheduledPayload
        {
            GuildId = 77U,
            Bonus = 500
        });

        await using DatabasePartition partition = new(db, taskManager);
        Assert.True(completed.Wait(TimeSpan.FromSeconds(5)));

        Assert.True(db.Read(static s => s.TryFindByKey<uint, EfGuild>(77U, out EfGuild g) && g.Name == "Bonus_500"));
    }
}
