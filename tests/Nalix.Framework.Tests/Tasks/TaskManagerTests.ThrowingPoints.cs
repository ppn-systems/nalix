// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed partial class TaskManagerTests
{
    private static readonly TimeSpan s_signalTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task ScheduleRecurring_WhenWorkThrowsFatalException_RecordsOneFailureAndFaultsLoop()
    {
        using TaskManager manager = this.CreateManager();
        OutOfMemoryException fatal = new("simulated");
        ConcurrentQueue<DiagnosticLog> events = new();
        int runs = 0;
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new KeyValueObserver(e =>
        {
            if (e.Key == DiagnosticsEvents.Tasks.Failed && e.Value is DiagnosticLog log && ReferenceEquals(log.Exception, fatal))
            {
                events.Enqueue(log);
            }
        }));

        RecurringState state = (RecurringState)manager.ScheduleRecurring(
            "recurring.fatal",
            TimeSpan.FromMilliseconds(10),
            ct =>
            {
                _ = Interlocked.Increment(ref runs);
                throw fatal;
            },
            new RecurringOptions { NonReentrant = true });

        OutOfMemoryException thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() => state.Task!.WaitAsync(s_signalTimeout));

        Assert.Same(fatal, thrown);
        Assert.False(state.IsRunning);
        Assert.Equal(1, state.ConsecutiveFailures);
        Assert.Equal(1, state.TotalRuns);
        Assert.Equal(1, manager.RecurringErrorCount);
        Assert.Contains("recurring-error", Assert.Single(events).Message, StringComparison.Ordinal);
        Assert.Equal(1, state.Gate.CurrentCount);
        Assert.Equal(1, Volatile.Read(ref runs));
    }

    [Fact]
    public async Task ScheduleRecurring_WhenFailedSubscriberThrowsOnFatalReport_StillFaultsLoopWithWorkException()
    {
        using TaskManager manager = this.CreateManager();
        OutOfMemoryException fatal = new("simulated");
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new KeyValueObserver(e =>
        {
            if (e.Key == DiagnosticsEvents.Tasks.Failed && e.Value is DiagnosticLog log && ReferenceEquals(log.Exception, fatal))
            {
                throw new InvalidOperationException("subscriber");
            }
        }));

        RecurringState state = (RecurringState)manager.ScheduleRecurring(
            "recurring.fatal.subscriber",
            TimeSpan.FromMilliseconds(10),
            _ => throw fatal);

        OutOfMemoryException thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() => state.Task!.WaitAsync(s_signalTimeout));

        Assert.Same(fatal, thrown);
        Assert.False(state.IsRunning);
        Assert.Equal(1, manager.RecurringErrorCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduleWorker_WhenCallbackThrowsFatalException_FreesSlotsAndFaultsTask(bool workFails)
    {
        using TaskManager manager = this.CreateSingleSlotManager();
        OutOfMemoryException fatal = new("simulated");
        string group = $"group-callback-fatal-{workFails}";

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.callback.fatal",
            group,
            (_, _) => workFails ? throw new InvalidOperationException("work") : ValueTask.CompletedTask,
            new WorkerOptions
            {
                GroupConcurrencyLimit = 1,
                RetainFor = TimeSpan.FromMinutes(1),
                OnCompleted = _ => throw fatal,
                OnFailed = (_, _) => throw fatal
            });

        OutOfMemoryException thrown = await Assert.ThrowsAsync<OutOfMemoryException>(
            () => ((WorkerState)handle).Completion.WaitAsync(s_signalTimeout));

        Assert.Same(fatal, thrown);
        await RunNextWorkerOfGroupAsync(manager, group);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduleWorker_WhenFailedSubscriberThrowsOnCallbackError_FreesSlotsAndFaultsTask(bool workFails)
    {
        using TaskManager manager = this.CreateSingleSlotManager();
        InvalidOperationException callbackError = new("callback");
        NotSupportedException subscriberError = new("subscriber");
        string group = $"group-callback-subscriber-{workFails}";
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new KeyValueObserver(e =>
        {
            if (e.Key == DiagnosticsEvents.Tasks.Failed && e.Value is DiagnosticLog log && ReferenceEquals(log.Exception, callbackError))
            {
                throw subscriberError;
            }
        }));

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.callback.subscriber",
            group,
            (_, _) => workFails ? throw new InvalidOperationException("work") : ValueTask.CompletedTask,
            new WorkerOptions
            {
                GroupConcurrencyLimit = 1,
                RetainFor = TimeSpan.FromMinutes(1),
                OnCompleted = _ => throw callbackError,
                OnFailed = (_, _) => throw callbackError
            });

        NotSupportedException thrown = await Assert.ThrowsAsync<NotSupportedException>(
            () => ((WorkerState)handle).Completion.WaitAsync(s_signalTimeout));

        Assert.Same(subscriberError, thrown);
        await RunNextWorkerOfGroupAsync(manager, group);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ThreadPriority.Normal)]
    public async Task ScheduleWorker_WhenStartedSubscriberThrows_NeverRunsWorkAndKeepsGlobalLimit(ThreadPriority? osPriority)
    {
        using TaskManager manager = this.CreateSingleSlotManager();
        using ManualResetEventSlim workLaunched = new();
        TaskCompletionSource<bool> release = TaskManagerTestHost.CreateCompletionSource<bool>();
        string group = $"group-started-throws-{osPriority}";
        using IDisposable subscription = SubscribeThrowingStarted(group, workLaunched);

        _ = Assert.Throws<NotSupportedException>(() => manager.ScheduleWorker(
            "worker.started.victim",
            group,
            async (_, _) =>
            {
                workLaunched.Set();
                _ = await release.Task.ConfigureAwait(false);
            },
            new WorkerOptions { OSPriority = osPriority }));
        subscription.Dispose();

        await AssertOneWorkerAtATimeAsync(manager, release);

        Assert.False(workLaunched.IsSet);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ThreadPriority.Normal)]
    public async Task ScheduleWorker_WhenStartedSubscriberThrowsForQueuedWorker_NeverRunsWorkAndKeepsGlobalLimit(
        ThreadPriority? osPriority)
    {
        using TaskManager manager = this.CreateSingleSlotManager();
        using ManualResetEventSlim workLaunched = new();
        TaskCompletionSource<bool> release = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> unblock = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> thrown = TaskManagerTestHost.CreateCompletionSource<bool>();
        string group = $"group-started-queued-{osPriority}";
        using IDisposable subscription = SubscribeThrowingStarted(group, workLaunched, thrown);

        _ = manager.ScheduleWorker(
            "worker.started.blocker",
            "group-started-blocker",
            async (_, _) => _ = await unblock.Task.ConfigureAwait(false));
        _ = manager.ScheduleWorker(
            "worker.started.queued",
            group,
            async (_, _) =>
            {
                workLaunched.Set();
                _ = await release.Task.ConfigureAwait(false);
            },
            new WorkerOptions { OSPriority = osPriority });

        _ = unblock.TrySetResult(true);
        _ = await thrown.Task.WaitAsync(s_signalTimeout);

        await AssertOneWorkerAtATimeAsync(manager, release);

        Assert.False(workLaunched.IsSet);
    }

    [Fact]
    public void ScheduleWorker_AfterStartedSubscriberThrows_AcceptsAnotherGroupLimit()
    {
        using TaskManager manager = this.CreateSingleSlotManager();
        using ManualResetEventSlim workLaunched = new();
        const string Group = "group-started-limit";
        using IDisposable subscription = SubscribeThrowingStarted(Group, workLaunched);
        _ = Assert.Throws<NotSupportedException>(() => manager.ScheduleWorker(
            "worker.started.limit",
            Group,
            (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { GroupConcurrencyLimit = 1 }));
        subscription.Dispose();

        IWorkerHandle next = manager.ScheduleWorker(
            "worker.started.limit.next",
            Group,
            (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { GroupConcurrencyLimit = 2 });

        Assert.NotNull(next);
    }

    /// <summary>
    /// Throws from the start event of one group. It first gives the work time to start: a launch that precedes the
    /// event then shows up every time, while a launch that follows it can never happen during the wait.
    /// </summary>
    private static IDisposable SubscribeThrowingStarted(
        string group, ManualResetEventSlim workLaunched, TaskCompletionSource<bool>? thrown = null)
        => DiagnosticsEvents.Source.Subscribe(new KeyValueObserver(e =>
        {
            if (e.Key == DiagnosticsEvents.Tasks.Started && e.Value is DiagnosticLog log
                && log.Message.Contains($"group={group} ", StringComparison.Ordinal))
            {
                _ = workLaunched.Wait(TimeSpan.FromSeconds(2));
                _ = thrown?.TrySetResult(true);
                throw new NotSupportedException("subscriber");
            }
        }));

    private static async Task AssertOneWorkerAtATimeAsync(TaskManager manager, TaskCompletionSource<bool> releaseVictim)
    {
        TaskCompletionSource<bool> firstStarted = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> firstRelease = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> secondStarted = TaskManagerTestHost.CreateCompletionSource<bool>();

        _ = manager.ScheduleWorker(
            "worker.probe.first",
            "group-probe",
            async (_, _) =>
            {
                _ = firstStarted.TrySetResult(true);
                _ = await firstRelease.Task.ConfigureAwait(false);
            });
        _ = manager.ScheduleWorker(
            "worker.probe.second",
            "group-probe",
            (_, _) =>
            {
                _ = secondStarted.TrySetResult(true);
                return ValueTask.CompletedTask;
            });
        _ = await firstStarted.Task.WaitAsync(s_signalTimeout);

        Assert.Equal(1, manager.PeakRunningWorkerCount);
        Assert.False(secondStarted.Task.IsCompleted);

        _ = releaseVictim.TrySetResult(true);
        _ = firstRelease.TrySetResult(true);
        _ = await secondStarted.Task.WaitAsync(s_signalTimeout);
    }

    private static async Task RunNextWorkerOfGroupAsync(TaskManager manager, string group)
    {
        TaskCompletionSource<bool> ran = TaskManagerTestHost.CreateCompletionSource<bool>();

        IWorkerHandle next = manager.ScheduleWorker(
            "worker.callback.next",
            group,
            (_, _) =>
            {
                _ = ran.TrySetResult(true);
                return ValueTask.CompletedTask;
            },
            new WorkerOptions { GroupConcurrencyLimit = 1 });

        _ = await ran.Task.WaitAsync(s_signalTimeout);
        await ((WorkerState)next).Completion.WaitAsync(s_signalTimeout);
        Assert.StartsWith("Workers: 0 running", manager.Title, StringComparison.Ordinal);
    }
}
