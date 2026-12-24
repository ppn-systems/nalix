// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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
    [Theory]
    [InlineData(null)]
    [InlineData(ThreadPriority.Normal)]
    public async Task ScheduleWorker_WhenWorkThrowsFatalException_InvokesOnlyOnFailedAndFaultsTask(ThreadPriority? osPriority)
    {
        using TaskManager manager = this.CreateManager();
        InvalidProgramException fatal = new("simulated");
        ConcurrentQueue<Exception> failures = new();
        int completedCalls = 0;

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.fatal.callbacks",
            "group-fatal-callbacks",
            (_, _) => throw fatal,
            new WorkerOptions
            {
                OSPriority = osPriority,
                RetainFor = TimeSpan.FromMinutes(1),
                OnCompleted = _ => Interlocked.Increment(ref completedCalls),
                OnFailed = (_, ex) => failures.Enqueue(ex)
            });

        InvalidProgramException thrown = await Assert.ThrowsAsync<InvalidProgramException>(
            () => ((WorkerState)handle).Completion.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Same(fatal, thrown);
        Assert.Same(fatal, Assert.Single(failures));
        Assert.Equal(0, Volatile.Read(ref completedCalls));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ThreadPriority.Normal)]
    public async Task WorkerErrorCount_WhenWorkThrowsFatalException_RisesByOne(ThreadPriority? osPriority)
    {
        using TaskManager manager = this.CreateManager();
        int before = manager.WorkerErrorCount;

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.fatal.count",
            "group-fatal-count",
            (_, _) => throw new InvalidProgramException("simulated"),
            new WorkerOptions { OSPriority = osPriority, RetainFor = TimeSpan.FromMinutes(1) });

        _ = await Assert.ThrowsAsync<InvalidProgramException>(
            () => ((WorkerState)handle).Completion.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Equal(before + 1, manager.WorkerErrorCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ThreadPriority.Normal)]
    public async Task ScheduleWorker_WhenWorkThrowsFatalException_WritesFailedEventOnce(ThreadPriority? osPriority)
    {
        using TaskManager manager = this.CreateManager();
        InvalidProgramException fatal = new("simulated");
        ConcurrentQueue<DiagnosticLog> events = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new KeyValueObserver(e =>
        {
            if (e.Key == DiagnosticsEvents.Tasks.Failed && e.Value is DiagnosticLog log && ReferenceEquals(log.Exception, fatal))
            {
                events.Enqueue(log);
            }
        }));

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.fatal.event",
            "group-fatal-event",
            (_, _) => throw fatal,
            new WorkerOptions { OSPriority = osPriority, RetainFor = TimeSpan.FromMinutes(1) });

        _ = await Assert.ThrowsAsync<InvalidProgramException>(
            () => ((WorkerState)handle).Completion.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Contains("worker-error", Assert.Single(events).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ThreadPriority.Normal)]
    public async Task ScheduleWorker_WhenRetainedWorkThrowsFatalException_StopsRunningAndIsCleanedUp(ThreadPriority? osPriority)
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(1),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 8
        });

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.fatal.retained",
            "group-fatal-retained",
            (_, _) => throw new InvalidProgramException("simulated"),
            new WorkerOptions { OSPriority = osPriority, RetainFor = TimeSpan.FromMilliseconds(100) });

        _ = await Assert.ThrowsAsync<InvalidProgramException>(
            () => ((WorkerState)handle).Completion.WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.False(handle.IsRunning);
        await TaskManagerTestHost.WaitUntilAsync(
            () => !manager.GetWorkers(runningOnly: false).Contains(handle),
            TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ThreadPriority.Normal)]
    public async Task ScheduleWorker_AfterWorkThrowsFatalException_RunsNextWorkerOfFullGroup(ThreadPriority? osPriority)
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromMinutes(1),
            DynamicAdjustmentEnabled = false,
            MaxWorkers = 1
        });
        TaskCompletionSource<bool> nextRan = TaskManagerTestHost.CreateCompletionSource<bool>();

        // Retained, so the group keeps its gate and the next worker must get the same slot back.
        IWorkerHandle failed = manager.ScheduleWorker(
            "worker.fatal.slot",
            "group-fatal-slot",
            (_, _) => throw new InvalidProgramException("simulated"),
            new WorkerOptions { OSPriority = osPriority, GroupConcurrencyLimit = 1, RetainFor = TimeSpan.FromMinutes(1) });

        _ = await Assert.ThrowsAsync<InvalidProgramException>(
            () => ((WorkerState)failed).Completion.WaitAsync(TimeSpan.FromSeconds(15)));

        _ = manager.ScheduleWorker(
            "worker.fatal.next",
            "group-fatal-slot",
            (_, _) =>
            {
                _ = nextRan.TrySetResult(true);
                return ValueTask.CompletedTask;
            },
            new WorkerOptions { GroupConcurrencyLimit = 1 });

        Assert.True(await nextRan.Task.WaitAsync(TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task ScheduleWorker_WhenWorkThrowsNonFatalException_InvokesOnlyOnFailedWithoutFaultingTask()
    {
        using TaskManager manager = this.CreateManager();
        InvalidOperationException error = new("simulated");
        ConcurrentQueue<Exception> failures = new();
        int completedCalls = 0;

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.nonfatal",
            "group-nonfatal",
            (_, _) => throw error,
            new WorkerOptions
            {
                RetainFor = TimeSpan.FromMinutes(1),
                OnCompleted = _ => Interlocked.Increment(ref completedCalls),
                OnFailed = (_, ex) => failures.Enqueue(ex)
            });

        await ((WorkerState)handle).Completion.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Same(error, Assert.Single(failures));
        Assert.Equal(0, Volatile.Read(ref completedCalls));
        Assert.Equal(1, manager.WorkerErrorCount);
        Assert.False(handle.IsRunning);
    }

    [Fact]
    public async Task CancelWorker_WhenWorkAlreadyStarted_InvokesOnlyOnCompleted()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> started = TaskManagerTestHost.CreateCompletionSource<bool>();
        int completedCalls = 0;
        int failedCalls = 0;

        IWorkerHandle handle = manager.ScheduleWorker(
            "worker.cancel.started",
            "group-cancel-started",
            async (context, ct) =>
            {
                _ = started.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            },
            new WorkerOptions
            {
                RetainFor = TimeSpan.FromMinutes(1),
                OnCompleted = _ => Interlocked.Increment(ref completedCalls),
                OnFailed = (_, _) => Interlocked.Increment(ref failedCalls)
            });
        _ = await started.Task.WaitAsync(TimeSpan.FromSeconds(15));

        manager.CancelWorker(handle.Id);
        await ((WorkerState)handle).Completion.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, Volatile.Read(ref completedCalls));
        Assert.Equal(0, Volatile.Read(ref failedCalls));
        Assert.Equal(0, manager.WorkerErrorCount);
        Assert.False(handle.IsRunning);
    }
}
