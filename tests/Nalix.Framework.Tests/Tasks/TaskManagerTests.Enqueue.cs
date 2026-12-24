// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed partial class TaskManagerTests
{
    [Fact]
    public void ScheduleWorker_WhenQueuedWorkerFinishesBeforeScheduleReturns_ReturnsHandle()
    {
        // The dispatcher can run a queued worker and dispose its token source while the scheduling thread is still
        // inside ScheduleWorker. The window is a few instructions wide, so hit it with many short-lived workers from
        // more threads than there are processors, which gets scheduling threads preempted inside it.
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(5),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 1
        });

        const int Schedules = 20_000;
        const int MaxBacklog = 4;
        int claimed = 0;
        int finished = 0;
        Exception? failure = null;
        WorkerOptions options = new() { RetainFor = TimeSpan.Zero };
        Func<IWorkerContext, CancellationToken, ValueTask> work = (_, _) =>
        {
            _ = Interlocked.Increment(ref finished);
            return ValueTask.CompletedTask;
        };

        Thread[] schedulers = new Thread[Math.Max(16, System.Environment.ProcessorCount * 4)];
        for (int i = 0; i < schedulers.Length; i++)
        {
            schedulers[i] = new Thread(() =>
            {
                while (Volatile.Read(ref failure) is null)
                {
                    int next = Interlocked.Increment(ref claimed);
                    if (next > Schedules)
                    {
                        return;
                    }

                    // Keep the queue short: a worker behind a long backlog cannot finish during its own scheduling.
                    SpinWait spin = new();
                    while (next - Volatile.Read(ref finished) > MaxBacklog && Volatile.Read(ref failure) is null)
                    {
                        spin.SpinOnce();
                    }

                    try
                    {
                        _ = manager.ScheduleWorker("race.queued", "group-queued-race", work, options);
                    }
                    catch (Exception ex)
                    {
                        _ = Interlocked.CompareExchange(ref failure, ex, null);
                    }
                }
            })
            {
                IsBackground = true
            };
            schedulers[i].Start();
        }

        foreach (Thread scheduler in schedulers)
        {
            Assert.True(scheduler.Join(TimeSpan.FromSeconds(60)), "A scheduling thread did not finish.");
        }

        Assert.Null(failure);
    }

    [Fact]
    public async Task ScheduleWorker_WhenQueuedWithCancelledToken_RemovesWorkerWithoutRunningIt()
    {
        using TaskManager manager = this.CreateSingleSlotManager();
        TaskCompletionSource<bool> releaseBlocker = TaskManagerTestHost.CreateCompletionSource<bool>();
        int queuedRan = 0;

        _ = manager.ScheduleWorker(
            "worker.blocker",
            "group-precancelled-a",
            async (context, cancellationToken) => _ = await releaseBlocker.Task.WaitAsync(cancellationToken).ConfigureAwait(false));

        // The only slot is held, so this worker goes through the queue.
        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.precancelled",
            "group-precancelled-b",
            (context, cancellationToken) =>
            {
                _ = Interlocked.Exchange(ref queuedRan, 1);
                return ValueTask.CompletedTask;
            },
            new WorkerOptions { CancellationToken = new CancellationToken(canceled: true), RetainFor = TimeSpan.Zero });

        // Removed by the time ScheduleWorker returned, while the blocker still holds the slot.
        Assert.False(manager.TryGetWorker(handle.Id, out _));
        await manager.WaitGroupAsync("group-precancelled-b").WaitAsync(TimeSpan.FromSeconds(15));

        _ = releaseBlocker.TrySetResult(true);
        Assert.Equal(0, Volatile.Read(ref queuedRan));
        Assert.Equal(0, handle.TotalRuns);
    }
}
