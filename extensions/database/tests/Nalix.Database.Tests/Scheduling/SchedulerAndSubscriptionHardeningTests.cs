// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Abstractions.Concurrency;
using Nalix.Database.Concurrency;
using Nalix.Database.Migrations;
using Nalix.Database.Scheduling;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests.Scheduling;

public sealed class SchedulerAndSubscriptionHardeningTests
{
    [Fact]
    public void DispatchDueJobs_WhenHandlerThrowsTaskCanceledException_RecordsBackoffInsteadOfLivelocking()
    {
        SteppingTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .UseTimeProvider(clock)
            .Build();

        ulong jobId = db.ExecuteTransaction(clock.GetUtcNow(), static (tx, now) =>
            tx.ScheduleOnce("cancel_job", now), out _);

        db.Scheduler.RegisterHandler("cancel_job", static (_, _) =>
            throw new TaskCanceledException("Simulated internal cancellation."));

        int dispatched = db.Scheduler.DispatchDueJobs();
        Assert.Equal(1, dispatched);

        Assert.True(db.Scheduler.TryGetJob(jobId, out ScheduledJobRow afterFailure));
        Assert.Equal(1, afterFailure.RetryCount);
        Assert.True(afterFailure.NextRunAtUnixMs > clock.GetUtcNow().ToUnixTimeMilliseconds());
        Assert.Equal(0, db.Scheduler.DispatchDueJobs());
    }

    [Fact]
    public void DispatchDueJobs_WhenSelfRescheduledOneShotAndRecurring_PreservesCustomNextRunAtUnixMs()
    {
        SteppingTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .UseTimeProvider(clock)
            .Build();

        long nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        long customOneShotNextMs = nowMs + 60_000L;
        long customRecurringNextMs = nowMs + 120_000L;

        ulong oneShotId = 0UL;
        ulong recurringId = 0UL;
        _ = db.ExecuteTransaction(clock.GetUtcNow(), (tx, now) =>
        {
            oneShotId = tx.ScheduleOnce("self_oneshot", now);
            recurringId = tx.ScheduleRecurring("self_recurring", TimeSpan.FromSeconds(5), initialDelay: TimeSpan.Zero);
        });

        db.Scheduler.RegisterHandler("self_oneshot", (tx, job) =>
        {
            job.NextRunAtUnixMs = customOneShotNextMs;
            _ = tx.Table<ulong, ScheduledJobRow>().Update(in job);
        });

        db.Scheduler.RegisterHandler("self_recurring", (tx, job) =>
        {
            job.NextRunAtUnixMs = customRecurringNextMs;
            _ = tx.Table<ulong, ScheduledJobRow>().Update(in job);
        });

        Assert.Equal(2, db.Scheduler.DispatchDueJobs());

        Assert.True(db.Scheduler.TryGetJob(oneShotId, out ScheduledJobRow updatedOneShot));
        Assert.Equal(customOneShotNextMs, updatedOneShot.NextRunAtUnixMs);

        Assert.True(db.Scheduler.TryGetJob(recurringId, out ScheduledJobRow updatedRecurring));
        Assert.Equal(customRecurringNextMs, updatedRecurring.NextRunAtUnixMs);
    }

    [Fact]
    public void RegisterHandler_WithTypedScheduledJobRowLambda_CompilesAndExecutes()
    {
        SteppingTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .UseTimeProvider(clock)
            .Build();

        ulong executedJobId = 0UL;
        db.Scheduler.RegisterHandler("typed_row_job", (DatabaseTransaction tx, ScheduledJobRow job) =>
        {
            executedJobId = job.Id;
        });

        ulong scheduledId = db.ExecuteTransaction(clock.GetUtcNow(), static (tx, now) =>
            tx.ScheduleOnce("typed_row_job", now), out _);

        Assert.Equal(1, db.Scheduler.DispatchDueJobs());
        Assert.Equal(scheduledId, executedJobId);
    }

    [Fact]
    public void DispatchDueJobs_WithHighRetryCount_DoesNotOverflowBackoffShift()
    {
        SteppingTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .UseTimeProvider(clock)
            .Build();

        long nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        ulong jobId = db.ExecuteTransaction(nowMs, static (tx, ts) =>
        {
            ScheduledJobRow inserted = tx.Table<ulong, ScheduledJobRow>().Insert(new ScheduledJobRow
            {
                JobType = "high_retry_job",
                NextRunAtUnixMs = ts,
                IntervalMs = 0L,
                RetryCount = 100,
                MaxRetries = 200
            });
            return inserted.Id;
        }, out _);

        db.Scheduler.RegisterHandler("high_retry_job", static (_, _) =>
        {
            throw new InvalidOperationException("Trigger backoff.");
        });

        Assert.Equal(1, db.Scheduler.DispatchDueJobs());
        Assert.True(db.Scheduler.TryGetJob(jobId, out ScheduledJobRow after));
        Assert.Equal(101, after.RetryCount);
        Assert.True(after.NextRunAtUnixMs > nowMs);
    }

    [Fact]
    public void Subscriptions_WhenOneSubscriberThrowsOrDisposesReentrant_DeliversToOthersAndStaysHealthy()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<uint, HardeningFaction>()
            .Build();

        int sub2Calls = 0;
        IDisposable? selfSub = null;
        bool selfDisposedInCallback = false;

        using IDisposable sub1 = db.Subscriptions.Subscribe<HardeningFaction>(static (_, _) =>
            throw new InvalidOperationException("Subscriber 1 failure."));

        using IDisposable sub2 = db.Subscriptions.Subscribe<HardeningFaction>((_, changes) =>
            sub2Calls += changes.Length);

        selfSub = db.Subscriptions.Subscribe<HardeningFaction>((_, _) =>
        {
            if (!selfDisposedInCallback)
            {
                selfDisposedInCallback = true;
                selfSub?.Dispose();
            }
        });

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "First" });
        });

        Assert.Equal(1, sub2Calls);
        Assert.True(selfDisposedInCallback);

        _ = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Insert(new HardeningFaction { Id = 2U, Name = "Second" });
        });

        Assert.Equal(2, sub2Calls);
        selfSub.Dispose();
    }

    [Fact]
    public void Migrate_WithActiveSubscription_FlushesStagedDeltas()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .Configure(static opts => opts.AutoMigrateOnStartup = false)
            .RegisterTable<uint, WalEvoAccountV2>()
            .AddMigration(new WalEvoMigration())
            .Build();

        int migratedEvents = 0;
        using IDisposable sub = db.Subscriptions.Subscribe<MigrationHistoryRow>((_, changes) =>
        {
            for (int i = 0; i < changes.Length; i++)
            {
                if (changes[i].Action == ChangeAction.Insert)
                {
                    migratedEvents++;
                }
            }
        });

        int applied = db.Migrate();
        Assert.Equal(1, applied);
        Assert.Equal(1, migratedEvents);
    }

    [Fact]
    public void Build_WithUseVolatileMemoryThenUseDirectoryOrUseInMemoryStorage_RespectsFinalStorageMode()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_builder_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource durable = new DatabaseDataSourceBuilder()
                .UseVolatileMemory()
                .UseDirectory(tempDir)
                .RegisterTable<uint, HardeningFaction>()
                .Build())
            {
                _ = durable.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "DurableOnDisk" });
                });
            }

            Assert.True(Directory.Exists(tempDir));
            Assert.NotEmpty(Directory.GetFiles(tempDir, "*.seg"));

            using (DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .RegisterTable<uint, HardeningFaction>()
                .Build())
            {
                reopened.Read(static snap =>
                {
                    Assert.Equal(1, snap.Count<uint, HardeningFaction>());
                    Assert.True(snap.TryFindByKey<uint, HardeningFaction>(1U, out HardeningFaction faction));
                    Assert.Equal("DurableOnDisk", faction.Name);
                });
            }

            string unusedDir = Path.Combine(tempDir, "ignored_dir");
            using DatabaseDataSource inMemory = new DatabaseDataSourceBuilder()
                .UseDirectory(unusedDir)
                .UseInMemoryStorage()
                .RegisterTable<uint, HardeningFaction>()
                .Build();

            _ = inMemory.ExecuteTransaction(static tx =>
            {
                _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "InMemoryOnly" });
            });

            Assert.False(Directory.Exists(unusedDir));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Dispose_WhenTaskManagerWorkerCapacityIsExhausted_DoesNotDeadlock()
    {
        using TaskManager taskManager = new(new TaskManagerOptions { MaxWorkers = 1 });
        using ManualResetEventSlim blockerStarted = new(false);
        using ManualResetEventSlim releaseBlocker = new(false);

        IWorkerHandle blocker = taskManager.ScheduleWorker(
            name: "test.blocker",
            group: "test",
            work: (_, _) =>
            {
                blockerStarted.Set();
                releaseBlocker.Wait();
                return ValueTask.CompletedTask;
            });

        try
        {
            Assert.True(blockerStarted.Wait(TimeSpan.FromSeconds(5)));

            using DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseVolatileMemory()
                .RegisterTable<uint, HardeningFaction>()
                .Build();

            DatabasePartition partition = new(db, taskManager);

            Task disposeTask = Task.Run(() => partition.Dispose());
            bool completed = disposeTask.Wait(TimeSpan.FromSeconds(5));
            Assert.True(completed);
        }
        finally
        {
            releaseBlocker.Set();
            blocker.Dispose();
        }
    }
}
