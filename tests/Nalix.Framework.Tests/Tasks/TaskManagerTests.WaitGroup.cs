// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed partial class TaskManagerTests
{
    [Fact]
    public async Task WaitGroupAsync_WhenGroupWorkerIsQueued_WaitsUntilWorkerFinishes()
    {
        TaskManager manager = this.CreateSingleSlotManager();
        TaskCompletionSource<bool> releaseBlocker = TaskManagerTestHost.CreateCompletionSource<bool>();
        int queuedRan = 0;

        _ = manager.ScheduleWorker(
            "worker.blocker",
            "group-wait-a",
            async (context, cancellationToken) => _ = await releaseBlocker.Task.WaitAsync(cancellationToken).ConfigureAwait(false));

        _ = manager.ScheduleWorker(
            "worker.queued",
            "group-wait-b",
            (context, cancellationToken) =>
            {
                _ = Interlocked.Exchange(ref queuedRan, 1);
                return ValueTask.CompletedTask;
            });

        Task wait = manager.WaitGroupAsync("group-wait-b");

        Assert.False(wait.IsCompleted);

        _ = releaseBlocker.TrySetResult(true);

        await wait.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, Volatile.Read(ref queuedRan));
    }

    [Fact]
    public async Task WaitGroupAsync_WhenQueuedWorkerFailsToStart_Completes()
    {
        TaskManager manager = this.CreateSingleSlotManager();
        TaskCompletionSource<bool> releaseBlocker = TaskManagerTestHost.CreateCompletionSource<bool>();

        _ = manager.ScheduleWorker(
            "worker.blocker",
            "group-wait-a",
            async (context, cancellationToken) => _ = await releaseBlocker.Task.WaitAsync(cancellationToken).ConfigureAwait(false));

        _ = manager.ScheduleWorker(
            "worker.limit-one",
            "group-wait-b",
            (context, cancellationToken) => ValueTask.CompletedTask,
            new WorkerOptions { GroupConcurrencyLimit = 1 });

        // Conflicting group limit: the dispatcher rejects this worker when it tries to start it.
        _ = manager.ScheduleWorker(
            "worker.limit-two",
            "group-wait-b",
            (context, cancellationToken) => ValueTask.CompletedTask,
            new WorkerOptions { GroupConcurrencyLimit = 2 });

        Task wait = manager.WaitGroupAsync("group-wait-b");

        Assert.False(wait.IsCompleted);

        _ = releaseBlocker.TrySetResult(true);

        await wait.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task WaitGroupAsync_WhenManagerDisposedWithQueuedWorker_Completes()
    {
        TaskManager manager = this.CreateSingleSlotManager();
        TaskCompletionSource<bool> releaseBlocker = TaskManagerTestHost.CreateCompletionSource<bool>();

        _ = manager.ScheduleWorker(
            "worker.blocker",
            "group-wait-a",
            async (context, cancellationToken) => _ = await releaseBlocker.Task.WaitAsync(cancellationToken).ConfigureAwait(false));

        _ = manager.ScheduleWorker(
            "worker.queued",
            "group-wait-b",
            (context, cancellationToken) => ValueTask.CompletedTask);

        Task wait = manager.WaitGroupAsync("group-wait-b");

        Assert.False(wait.IsCompleted);

        manager.Dispose();

        await wait.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private TaskManager CreateSingleSlotManager() => this.CreateManager(new TaskManagerOptions
    {
        CleanupInterval = TimeSpan.FromSeconds(5),
        DynamicAdjustmentEnabled = false,
        MaxWorkers = 1,
        IsEnableLatency = true
    });
}
