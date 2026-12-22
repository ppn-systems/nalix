// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Identity;
using Nalix.Framework.Identifiers;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed partial class TaskManagerTests
{
    [Fact]
    public async Task CancelWorker_WhenWorkerExists_CancelsWork()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> started = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> cancelled = TaskManagerTestHost.CreateCompletionSource<bool>();

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.cancel",
            "group-a",
            async (context, cancellationToken) =>
            {
                _ = started.TrySetResult(true);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    _ = cancelled.TrySetResult(true);
                }
            },
            new WorkerOptions
            {
                RetainFor = TimeSpan.FromMinutes(1)
            });

        _ = await started.Task.WaitAsync(TimeSpan.FromSeconds(15));

        manager.CancelWorker(handle.Id);

        _ = await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task CancelWorker_WhenWorkerStillQueued_DoesNotRunWorkOrInvokeOnCompleted()
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(5),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 1
        });
        TaskCompletionSource<bool> blockerStarted = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> releaseBlocker = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> probeRan = TaskManagerTestHost.CreateCompletionSource<bool>();
        int workRan = 0;
        int completedCalls = 0;

        try
        {
            _ = manager.ScheduleWorker(
                "worker.queued.blocker",
                "group-queued",
                async (ctx, ct) =>
                {
                    _ = blockerStarted.TrySetResult(true);
                    _ = await releaseBlocker.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                });

            _ = await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

            IWorkerHandle queued = manager.ScheduleWorker(
                "worker.queued.cancelled",
                "group-queued",
                (_, _) =>
                {
                    _ = Interlocked.Increment(ref workRan);
                    return ValueTask.CompletedTask;
                },
                new WorkerOptions
                {
                    RetainFor = TimeSpan.FromMinutes(1),
                    OnCompleted = _ => Interlocked.Increment(ref completedCalls)
                });

            // MaxWorkers = 1, so the probe can only start after the cancelled worker has left the queue.
            _ = manager.ScheduleWorker("worker.queued.probe", "group-probe", (_, _) =>
            {
                _ = probeRan.TrySetResult(true);
                return ValueTask.CompletedTask;
            });

            manager.CancelWorker(queued.Id);
            _ = releaseBlocker.TrySetResult(true);

            _ = await probeRan.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(0, Volatile.Read(ref workRan));
            Assert.Equal(0, Volatile.Read(ref completedCalls));
            Assert.Equal(0, queued.TotalRuns);
        }
        finally
        {
            _ = releaseBlocker.TrySetResult(true);
        }
    }

    [Fact]
    public async Task CancelWorker_WhenWorkerStillQueued_IsRemovedOnceItsRetentionExpires()
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(1),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 1
        });
        TaskCompletionSource<bool> blockerStarted = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> releaseBlocker = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> probeRan = TaskManagerTestHost.CreateCompletionSource<bool>();

        try
        {
            _ = manager.ScheduleWorker(
                "worker.queued-retained.blocker",
                "group-queued-retained",
                async (ctx, ct) =>
                {
                    _ = blockerStarted.TrySetResult(true);
                    _ = await releaseBlocker.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                });

            _ = await blockerStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

            IWorkerHandle queued = manager.ScheduleWorker(
                "worker.queued-retained.cancelled",
                "group-queued-retained",
                (_, _) => ValueTask.CompletedTask,
                new WorkerOptions { RetainFor = TimeSpan.FromMilliseconds(10) });

            _ = manager.ScheduleWorker("worker.queued-retained.probe", "group-queued-retained-probe", (_, _) =>
            {
                _ = probeRan.TrySetResult(true);
                return ValueTask.CompletedTask;
            });

            manager.CancelWorker(queued.Id);
            _ = releaseBlocker.TrySetResult(true);

            _ = await probeRan.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // A worker cancelled before it ran is finished, so the periodic cleanup must release it
            // once its retention window passes instead of keeping it forever.
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            while (manager.TryGetWorker(queued.Id, out _) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            Assert.False(manager.TryGetWorker(queued.Id, out _));
            Assert.False(queued.IsRunning);
            Assert.Equal(0, queued.TotalRuns);
        }
        finally
        {
            _ = releaseBlocker.TrySetResult(true);
        }
    }

    [Fact]
    public void CancelWorker_WhenWorkerDoesNotExist_DoesNotThrow()
    {
        using TaskManager manager = this.CreateManager();

        manager.CancelWorker(Snowflake.NewId(SnowflakeType.Unknown));
    }

    [Fact]
    public async Task CancelGroup_WhenGroupThenAllCancelled_ReturnsExpectedCounts()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> groupAStarted = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> groupBStarted = TaskManagerTestHost.CreateCompletionSource<bool>();

        _ = manager.ScheduleWorker(
            "worker.a",
            "group-a",
            async (context, cancellationToken) =>
            {
                _ = groupAStarted.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            },
            new WorkerOptions { RetainFor = TimeSpan.FromMinutes(1) });

        _ = manager.ScheduleWorker(
            "worker.b",
            "group-b",
            async (context, cancellationToken) =>
            {
                _ = groupBStarted.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            },
            new WorkerOptions { RetainFor = TimeSpan.FromMinutes(1) });

        _ = await Task.WhenAll(
            groupAStarted.Task.WaitAsync(TimeSpan.FromSeconds(15)),
            groupBStarted.Task.WaitAsync(TimeSpan.FromSeconds(15)));

        int groupCancelled = manager.CancelGroup("group-a");
        int allCancelled = manager.CancelAllWorkers();

        Assert.Equal(1, groupCancelled);
        Assert.Equal(1, allCancelled);
    }

    [Fact]
    public async Task GetWorkers_WhenFilteredByGroupAndRunningState_ReturnsExpectedWorkers()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> runningWorkerStarted = TaskManagerTestHost.CreateCompletionSource<bool>();

        IWorkerHandle completedWorker = manager.ScheduleWorker(
            "worker.completed",
            "group-a",
            (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { RetainFor = TimeSpan.FromMinutes(1) });

        IWorkerHandle runningWorker = manager.ScheduleWorker(
            "worker.running",
            "group-b",
            async (context, cancellationToken) =>
            {
                _ = runningWorkerStarted.TrySetResult(true);
                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            },
            new WorkerOptions { RetainFor = TimeSpan.FromMinutes(1) });

        _ = await runningWorkerStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await TaskManagerTestHost.WaitUntilAsync(() => !completedWorker.IsRunning, TimeSpan.FromSeconds(15));

        IReadOnlyCollection<IWorkerHandle> runningOnly = manager.GetWorkers();
        IReadOnlyCollection<IWorkerHandle> allInGroupA = manager.GetWorkers(runningOnly: false, group: "group-a");

        Assert.Contains(runningWorker, runningOnly);
        Assert.DoesNotContain(completedWorker, runningOnly);
        _ = Assert.Single(allInGroupA);
        Assert.Contains(completedWorker, allInGroupA);
    }

    [Fact]
    public async Task SetGroupConcurrencyLimit_ThenScheduleWithConfiguredGroupLimit_RunsWorker()
    {
        using TaskManager manager = this.CreateManager();

        // A worker created the group's gate with its configured limit of 2 and is kept for diagnostics.
        IWorkerHandle first = manager.ScheduleWorker(
            "limit.first",
            "group-runtime-limit",
            (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { GroupConcurrencyLimit = 2, RetainFor = TimeSpan.FromMinutes(1) });
        await TaskManagerTestHost.WaitUntilAsync(() => !first.IsRunning && first.TotalRuns == 1, TimeSpan.FromSeconds(10));

        // The limit is raised at runtime; the group's workers keep the options they were declared with.
        manager.SetGroupConcurrencyLimit("group-runtime-limit", 4);

        TaskCompletionSource ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = manager.ScheduleWorker(
            "limit.second",
            "group-runtime-limit",
            (_, _) =>
            {
                _ = ran.TrySetResult();
                return ValueTask.CompletedTask;
            },
            new WorkerOptions { GroupConcurrencyLimit = 2, RetainFor = TimeSpan.Zero });

        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ScheduleWorker_WhenWorkBlocksSynchronously_ReturnsToCaller()
    {
        using TaskManager manager = new(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(5),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 4
        });
        using ManualResetEventSlim release = new(false);

        Task schedule = Task.Run(() => manager.ScheduleWorker("worker.sync-body", "group-sync", (context, ct) =>
        {
            _ = release.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
            return ValueTask.CompletedTask;
        }));

        try
        {
            Task winner = await Task.WhenAny(schedule, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.True(winner == schedule, "ScheduleWorker blocked its caller while the worker body ran synchronously.");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task ScheduleWorker_WhenQueuedWorkBlocksSynchronously_DispatcherStartsNextQueuedWorker()
    {
        using TaskManager manager = new(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(5),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 2
        });
        using ManualResetEventSlim releaseSync = new(false);
        TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource syncStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource quickRan = new(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            // Two running workers fill both slots, so the next two are queued for the dispatcher.
            _ = manager.ScheduleWorker("worker.a", "group-dispatch", async (context, ct) =>
            {
                _ = firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false);
            });
            _ = manager.ScheduleWorker("worker.b", "group-dispatch", async (context, ct) => await releaseFirst.Task.WaitAsync(ct).ConfigureAwait(false));
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            _ = Task.Run(() => manager.ScheduleWorker("worker.sync", "group-dispatch", (context, ct) =>
            {
                _ = syncStarted.TrySetResult();
                _ = releaseSync.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
                return ValueTask.CompletedTask;
            }));
            await Task.Delay(200);
            _ = manager.ScheduleWorker("worker.quick", "group-dispatch", (context, ct) =>
            {
                _ = quickRan.TrySetResult();
                return ValueTask.CompletedTask;
            });
            await Task.Delay(200);

            // Both slots free up; worker.sync takes one and blocks, worker.quick should take the other.
            _ = releaseFirst.TrySetResult();
            await syncStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task winner = await Task.WhenAny(quickRan.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.True(winner == quickRan.Task, "A queued worker did not start while another queued worker's body ran synchronously (a slot was free).");
        }
        finally
        {
            _ = releaseFirst.TrySetResult();
            releaseSync.Set();
        }
    }

    [Fact]
    public async Task ScheduleWorker_WhenWorkerWaitsOnGroupLimit_DoesNotHoldGlobalSlot()
    {
        using TaskManager manager = new(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(5),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 2
        });

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource otherRan = new(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            WorkerOptions capped = new() { GroupConcurrencyLimit = 1 };
            _ = manager.ScheduleWorker("capped.1", "group-capped", async (context, ct) =>
            {
                _ = firstStarted.TrySetResult();
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
            }, capped);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Waits on the group limit behind capped.1; only one worker runs, so one of the two global slots is free.
            _ = manager.ScheduleWorker("capped.2", "group-capped", async (context, ct) => await release.Task.WaitAsync(ct).ConfigureAwait(false), capped);
            _ = manager.ScheduleWorker("other", "group-other", (_, _) =>
            {
                _ = otherRan.TrySetResult();
                return ValueTask.CompletedTask;
            });

            Task winner = await Task.WhenAny(otherRan.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            Assert.True(winner == otherRan.Task, "A worker of another group did not start while only one worker ran (MaxWorkers = 2).");
        }
        finally
        {
            _ = release.TrySetResult();
        }
    }

    [Fact]
    public async Task SetGroupConcurrencyLimit_AfterGroupGoesIdle_KeepsRuntimeLimit()
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromMinutes(1),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 8
        });

        manager.SetGroupConcurrencyLimit("group-idle", 1);

        // A worker runs and leaves: the group has no workers left for a moment.
        IWorkerHandle first = manager.ScheduleWorker(
            "idle.first",
            "group-idle",
            (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { GroupConcurrencyLimit = 4, RetainFor = TimeSpan.Zero });
        await TaskManagerTestHost.WaitUntilAsync(
            () => !manager.GetWorkers(runningOnly: false, group: "group-idle").Contains(first),
            TimeSpan.FromSeconds(10));

        TaskCompletionSource<bool> holderEntered = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> releaseHolder = TaskManagerTestHost.CreateCompletionSource<bool>();
        _ = manager.ScheduleWorker(
            "idle.holder",
            "group-idle",
            async (context, ct) =>
            {
                _ = holderEntered.TrySetResult(true);
                _ = await releaseHolder.Task.WaitAsync(ct).ConfigureAwait(false);
            },
            new WorkerOptions { GroupConcurrencyLimit = 4, RetainFor = TimeSpan.Zero });
        _ = await holderEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // The runtime limit of 1 still applies, whatever the workers declare: the slot is taken, so this one is refused.
        int contenderRan = 0;
        IWorkerHandle contender = manager.ScheduleWorker(
            "idle.contender",
            "group-idle",
            async (context, ct) =>
            {
                _ = Interlocked.Exchange(ref contenderRan, 1);
                _ = await releaseHolder.Task.WaitAsync(ct).ConfigureAwait(false);
            },
            new WorkerOptions { GroupConcurrencyLimit = 4, TryAcquireSlotImmediately = true, RetainFor = TimeSpan.Zero });

        await TaskManagerTestHost.WaitUntilAsync(
            () => Volatile.Read(ref contenderRan) == 1 || !manager.GetWorkers(runningOnly: false, group: "group-idle").Contains(contender),
            TimeSpan.FromSeconds(10));
        _ = releaseHolder.TrySetResult(true);

        Assert.Equal(0, Volatile.Read(ref contenderRan));
    }

    [Fact]
    public async Task SetGroupConcurrencyLimit_WhenWorkersDeclareNoLimit_StillAppliesTheLimit()
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromMinutes(1),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 8
        });

        manager.SetGroupConcurrencyLimit("group-no-own-limit", 1);

        TaskCompletionSource<bool> holderEntered = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> releaseHolder = TaskManagerTestHost.CreateCompletionSource<bool>();
        _ = manager.ScheduleWorker(
            "nolimit.holder",
            "group-no-own-limit",
            async (context, ct) =>
            {
                _ = holderEntered.TrySetResult(true);
                _ = await releaseHolder.Task.WaitAsync(ct).ConfigureAwait(false);
            },
            new WorkerOptions { RetainFor = TimeSpan.Zero });
        _ = await holderEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Neither worker sets GroupConcurrencyLimit; the runtime limit of 1 must still keep the second one out.
        int contenderRan = 0;
        IWorkerHandle contender = manager.ScheduleWorker(
            "nolimit.contender",
            "group-no-own-limit",
            async (context, ct) =>
            {
                _ = Interlocked.Exchange(ref contenderRan, 1);
                _ = await releaseHolder.Task.WaitAsync(ct).ConfigureAwait(false);
            },
            new WorkerOptions { TryAcquireSlotImmediately = true, RetainFor = TimeSpan.Zero });

        await TaskManagerTestHost.WaitUntilAsync(
            () => Volatile.Read(ref contenderRan) == 1 || !manager.GetWorkers(runningOnly: false, group: "group-no-own-limit").Contains(contender),
            TimeSpan.FromSeconds(10));
        _ = releaseHolder.TrySetResult(true);

        Assert.Equal(0, Volatile.Read(ref contenderRan));
    }

    [Fact]
    public async Task SetGroupConcurrencyLimit_WhenShrinkingWhileWorkersActive_ConsumesDeficiencyOnRelease()
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromMinutes(1),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 8
        });

        int entered = 0;
        TaskCompletionSource allEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseInitial = new(TaskCreationOptions.RunContinuationsAsynchronously);

        IWorkerHandle[] initial = new IWorkerHandle[3];
        for (int i = 0; i < 3; i++)
        {
            initial[i] = manager.ScheduleWorker(
                $"shrink.init.{i}",
                "group-shrink",
                async (ctx, ct) =>
                {
                    if (Interlocked.Increment(ref entered) == 3)
                    {
                        _ = allEntered.TrySetResult();
                    }
                    await releaseInitial.Task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                },
                new WorkerOptions { GroupConcurrencyLimit = 3, RetainFor = TimeSpan.FromMinutes(1) });
        }

        await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Shrink group limit from 3 -> 1 while all 3 slots are held.
        manager.SetGroupConcurrencyLimit("group-shrink", 1);

        _ = releaseInitial.TrySetResult();
        await TaskManagerTestHost.WaitUntilAsync(() => !initial[0].IsRunning && !initial[1].IsRunning && !initial[2].IsRunning, TimeSpan.FromSeconds(10));

        // Now verify Gate.SemaphoreSlim count is bounded <= 1 and a second worker cannot run concurrently.
        FieldInfo gatesField = typeof(TaskManager).GetField(
            "_groupGates",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        IDictionary gates = (IDictionary)gatesField.GetValue(manager)!;
        object? gateObj = gates["group-shrink"];
        Assert.NotNull(gateObj);
        SemaphoreSlim gateSem = (SemaphoreSlim)gateObj!.GetType().GetProperty("SemaphoreSlim")!.GetValue(gateObj)!;
        Assert.Equal(1, gateSem.CurrentCount);

        int concurrent = 0;
        int maxConcurrent = 0;
        TaskCompletionSource releaseFollowUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        for (int i = 0; i < 2; i++)
        {
            _ = manager.ScheduleWorker(
                $"shrink.after.{i}",
                "group-shrink",
                async (ctx, ct) =>
                {
                    int cur = Interlocked.Increment(ref concurrent);
                    int prevMax;
                    do
                    {
                        prevMax = Volatile.Read(ref maxConcurrent);
                    }
                    while (cur > prevMax && Interlocked.CompareExchange(ref maxConcurrent, cur, prevMax) != prevMax);

                    if (cur >= 2)
                    {
                        _ = secondEntered.TrySetResult();
                    }
                    _ = firstEntered.TrySetResult();
                    await releaseFollowUp.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    _ = Interlocked.Decrement(ref concurrent);
                },
                new WorkerOptions { GroupConcurrencyLimit = 1, RetainFor = TimeSpan.Zero });
        }

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _ = await Task.WhenAny(secondEntered.Task, Task.Delay(150));
        _ = releaseFollowUp.TrySetResult();
        await TaskManagerTestHost.WaitUntilAsync(() => manager.GetWorkers(runningOnly: true, group: "group-shrink").Count == 0, TimeSpan.FromSeconds(10));

        Assert.Equal(1, Volatile.Read(ref maxConcurrent));
    }

    [Fact]
    public async Task MonitorConcurrency_WhenCpuHigh_ScalesDownConcurrency()
    {
        // Drive the monitor with a synthetic CPU reading. Burning real CPU is not reliable on shared CI runners
        // (cgroup quotas, noisy neighbours, a second test host running at the same time).
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            DynamicAdjustmentEnabled = true,
            CpuWarmupDuration = TimeSpan.Zero,
            ObservingInterval = TimeSpan.FromMilliseconds(40),
            AdjustmentStreakRequired = 1,
            ThresholdHighCpu = 55.0,
            ThresholdLowCpu = 10.0,
            MaxWorkers = 4
        });

        typeof(TaskManager)
            .GetProperty("CpuUsageSampler", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, (Func<double>)(static () => 90.0));

        await TaskManagerTestHost.WaitUntilAsync(() => manager.ConcurrencyLimitRatio < 1.0, TimeSpan.FromSeconds(10));

        Assert.True(manager.ConcurrencyLimitRatio < 1.0);
    }

    [Fact]
    public async Task MonitorConcurrency_WhenObservingIntervalExceedsDelayLimit_DoesNotSpin()
    {
        // 60 days is past the ~49.7-day limit of Task.Delay. Created off the test thread: the monitor starts inside
        // the constructor, so a monitor that never yields would never let the constructor return.
        using TaskManager manager = await Task.Run(() => this.CreateManager(new TaskManagerOptions
        {
            DynamicAdjustmentEnabled = true,
            CpuWarmupDuration = TimeSpan.Zero,
            ObservingInterval = TimeSpan.FromDays(60),
            ThresholdHighCpu = 90.0,
            ThresholdLowCpu = 5.0,
            MaxWorkers = 4
        })).WaitAsync(TimeSpan.FromSeconds(10));

        int samples = 0;
        typeof(TaskManager)
            .GetProperty("CpuUsageSampler", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, (Func<double>)(() =>
            {
                _ = Interlocked.Increment(ref samples);
                return 50.0;
            }));

        await Task.Delay(300);

        Assert.True(Volatile.Read(ref samples) <= 1, $"Expected at most one sample, got {Volatile.Read(ref samples)}.");
    }

    [Fact]
    public async Task ScheduleWorker_WhenDynamicAdjustmentEnabledWithSingleWorkerSlot_RunsUserWorker()
    {
        // The concurrency monitor runs for the manager's whole lifetime. It must not hold one of the
        // MaxWorkers slots, or with MaxWorkers = 1 no user worker could ever start.
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            DynamicAdjustmentEnabled = true,
            CpuWarmupDuration = TimeSpan.Zero,
            ObservingInterval = TimeSpan.FromMilliseconds(40),
            ThresholdHighCpu = 90.0,
            ThresholdLowCpu = 5.0,
            MaxWorkers = 1
        });

        typeof(TaskManager)
            .GetProperty("CpuUsageSampler", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, (Func<double>)(static () => 50.0));

        TaskCompletionSource ran = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = manager.ScheduleWorker(
            "user.single-slot",
            "user",
            (_, _) =>
            {
                _ = ran.TrySetResult();
                return ValueTask.CompletedTask;
            },
            new WorkerOptions { RetainFor = TimeSpan.Zero });

        Task finished = await Task.WhenAny(ran.Task, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(ran.Task, finished);
    }

    [Fact]
    public async Task CancelAllWorkers_ConcurrentWithGroupSchedule_NeverEmitsGateObjectDisposedError()
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(1),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 8
        });

        ConcurrentQueue<Exception> gateDisposedErrors = new();
        using IDisposable sub = DiagnosticsEvents.Source.Subscribe(new KeyValueObserver(e =>
        {
            if (e.Key == DiagnosticsEvents.Tasks.Failed && e.Value is DiagnosticLog log && log.Exception is ObjectDisposedException)
            {
                gateDisposedErrors.Enqueue(log.Exception);
            }
        }));

        using CancellationTokenSource stop = new(TimeSpan.FromMilliseconds(400));
        Task scheduler = Task.Run(() =>
        {
            int idx = 0;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    _ = manager.ScheduleWorker(
                        $"race.{idx++}",
                        "group-race",
                        (_, _) => ValueTask.CompletedTask,
                        new WorkerOptions { GroupConcurrencyLimit = 2, RetainFor = TimeSpan.Zero });
                }
                catch (ObjectDisposedException ex)
                {
                    gateDisposedErrors.Enqueue(ex);
                }
                catch (InvalidOperationException)
                {
                }
            }
        });

        Task canceller = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                _ = manager.CancelAllWorkers();
            }
        });

        await Task.WhenAll(scheduler, canceller);
        Assert.Empty(gateDisposedErrors);
    }

    [Fact]
    public void ScheduleWorker_WithWorkerWithoutAttribute_UsesNormalPriority()
    {
        using TaskManager manager = this.CreateManager();

        IWorkerHandle handle = manager.ScheduleWorker(new PlainWorker());

        Assert.Equal(WorkerPriority.NORMAL, handle.Options.Priority);
    }

    [Fact]
    public void ScheduleWorker_WithAttributeThatSetsNoPriority_UsesNormalPriority()
    {
        using TaskManager manager = this.CreateManager();

        IWorkerHandle handle = manager.ScheduleWorker(new AttributedWorker());

        Assert.Equal(WorkerPriority.NORMAL, handle.Options.Priority);
    }

    [Fact]
    public void ScheduleWorker_WithAttributeThatAsksForLowPriority_UsesLowPriority()
    {
        using TaskManager manager = this.CreateManager();

        IWorkerHandle handle = manager.ScheduleWorker(new LowPriorityWorker());

        Assert.Equal(WorkerPriority.LOW, handle.Options.Priority);
    }

    [Fact]
    public void ScheduleWorker_WithWorkerWithoutAttribute_UsesSystemIdType()
    {
        using TaskManager manager = this.CreateManager();

        IWorkerHandle handle = manager.ScheduleWorker(new PlainWorker());

        Assert.Equal(SnowflakeType.System, handle.Options.IdType);
        Assert.Equal(SnowflakeType.System, handle.Id.Type);
    }

    [Fact]
    public void ScheduleWorker_WithAttributeThatSetsNoIdType_UsesSystemIdType()
    {
        using TaskManager manager = this.CreateManager();

        IWorkerHandle handle = manager.ScheduleWorker(new AttributedWorker());

        Assert.Equal(SnowflakeType.System, handle.Options.IdType);
        Assert.Equal(SnowflakeType.System, handle.Id.Type);
    }

    [Theory]
    [InlineData(0, 0, 1UL)]
    [InlineData(63, 0, 1UL << 63)]
    [InlineData(64, 1, 1UL)]
    [InlineData(130, 2, 1UL << 2)]
    public void BuildAffinityMask_ForCore_SetsOnlyThatCoresBit(int coreIndex, int expectedWord, ulong expectedBits)
    {
        ulong[] mask = TaskManager.BUILD_AFFINITY_MASK(coreIndex);

        // One bit per core, 64 cores per word: core 64 must not wrap around to core 0.
        Assert.Equal(expectedWord + 1, mask.Length);
        for (int i = 0; i < mask.Length; i++)
        {
            Assert.Equal(i == expectedWord ? expectedBits : 0UL, mask[i]);
        }
    }

    [Fact]
    public void BuildAffinityMask_WhenCoreIsNegative_Throws()
        => _ = Assert.Throws<ArgumentOutOfRangeException>(() => TaskManager.BUILD_AFFINITY_MASK(-1));

    [Fact]
    public async Task ScheduleWorker_WithOSPriorityAndProcessorAffinity_RunsWorkPinnedToThatCore()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<string?> ran = TaskManagerTestHost.CreateCompletionSource<string?>();

        _ = manager.ScheduleWorker(
            "worker.affinity",
            "group-affinity",
            (_, _) =>
            {
                // The work starts on the dedicated thread whose affinity was just set.
                _ = ran.TrySetResult(OperatingSystem.IsLinux() ? ReadAllowedCpus() : null);
                return ValueTask.CompletedTask;
            },
            new WorkerOptions
            {
                OSPriority = ThreadPriority.Normal,
                ProcessorAffinity = 0,
                RetainFor = TimeSpan.Zero
            });

        string? allowedCpus = await ran.Task.WaitAsync(TimeSpan.FromSeconds(15));

        if (OperatingSystem.IsLinux())
        {
            Assert.Equal("0", allowedCpus);
        }

        static string? ReadAllowedCpus()
        {
            foreach (string line in System.IO.File.ReadLines("/proc/thread-self/status"))
            {
                if (line.StartsWith("Cpus_allowed_list:", StringComparison.Ordinal))
                {
                    return line["Cpus_allowed_list:".Length..].Trim();
                }
            }

            return null;
        }
    }

    private sealed class PlainWorker : IWorker
    {
        public ValueTask ExecuteAsync(IWorkerContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Worker("worker.attributed", "group-attributed")]
    private sealed class AttributedWorker : IWorker
    {
        public ValueTask ExecuteAsync(IWorkerContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Worker("worker.attributed.low", "group-attributed", Priority = (int)WorkerPriority.LOW)]
    private sealed class LowPriorityWorker : IWorker
    {
        public ValueTask ExecuteAsync(IWorkerContext context, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class KeyValueObserver(Action<KeyValuePair<string, object?>> onNext)
        : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(KeyValuePair<string, object?> value) => onNext(value);
    }
}
