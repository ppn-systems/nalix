// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Identity;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed partial class TaskManagerTests
{
    [Fact]
    public void ScheduleRecurring_WhenArgumentsAreInvalid_ThrowsExpectedException()
    {
        using TaskManager manager = this.CreateManager();

        _ = Assert.Throws<ArgumentException>(() => manager.ScheduleRecurring("", TimeSpan.FromMilliseconds(10), _ => ValueTask.CompletedTask));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => manager.ScheduleRecurring("recurring", TimeSpan.Zero, _ => ValueTask.CompletedTask));
        _ = Assert.Throws<ArgumentNullException>(() => manager.ScheduleRecurring("recurring", TimeSpan.FromMilliseconds(10), null!));
    }

    [Fact]
    public void ScheduleRecurring_WhenNameAlreadyExists_ThrowsAndIncrementsErrorCount()
    {
        using TaskManager manager = this.CreateManager();

        _ = manager.ScheduleRecurring(
            "recurring.duplicate",
            TimeSpan.FromMilliseconds(50),
            _ => ValueTask.CompletedTask,
            new RecurringOptions
            {
                Jitter = TimeSpan.Zero,
                NonReentrant = false
            });

        _ = Assert.Throws<InternalErrorException>(() =>
            manager.ScheduleRecurring(
                "recurring.duplicate",
                TimeSpan.FromMilliseconds(50),
                _ => ValueTask.CompletedTask,
                new RecurringOptions
                {
                    Jitter = TimeSpan.Zero,
                    NonReentrant = false
                }));

        Assert.Equal(1, manager.RecurringErrorCount);
    }

    [Fact]
    public async Task ScheduleRecurring_WhenScheduled_RunsAndSupportsLookupAndCancel()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> executed = TaskManagerTestHost.CreateCompletionSource<bool>();

        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.run",
            TimeSpan.FromMilliseconds(50),
            cancellationToken =>
            {
                _ = executed.TrySetResult(true);
                return ValueTask.CompletedTask;
            },
            new RecurringOptions
            {
                Jitter = TimeSpan.Zero,
                NonReentrant = false
            });

        _ = await executed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await TaskManagerTestHost.WaitUntilAsync(() => handle.TotalRuns > 0, TimeSpan.FromSeconds(15));

        Assert.True(manager.TryGetRecurring("recurring.run", out IRecurringHandle? foundHandle));
        Assert.Same(handle, foundHandle);
        Assert.Equal("recurring.run", handle.Name);
        Assert.True(handle.TotalRuns > 0);
        _ = Assert.NotNull(handle.LastRunUtc);
        _ = Assert.NotNull(handle.NextRunUtc);

        manager.CancelRecurring("recurring.run");
    }

    [Fact]
    public async Task ScheduleRecurring_WhenNonReentrant_DoesNotOverlapRuns()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> entered = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> release = TaskManagerTestHost.CreateCompletionSource<bool>();
        int running = 0;
        int maxRunning = 0;

        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.nonreentrant",
            TimeSpan.FromMilliseconds(20),
            async cancellationToken =>
            {
                int current = Interlocked.Increment(ref running);
                maxRunning = Math.Max(maxRunning, current);
                _ = entered.TrySetResult(true);
                try
                {
                    _ = await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(true);
                }
                finally
                {
                    _ = Interlocked.Decrement(ref running);
                }
            },
            new RecurringOptions
            {
                Jitter = TimeSpan.Zero,
                NonReentrant = true
            });

        _ = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await Task.Delay(120).ConfigureAwait(true);
        _ = release.TrySetResult(true);
        await TaskManagerTestHost.WaitUntilAsync(() => handle.TotalRuns >= 1 && !handle.IsRunning, TimeSpan.FromSeconds(15));

        Assert.Equal(1, maxRunning);
        manager.CancelRecurring(handle.Name);
    }

    [Fact]
    public async Task GenerateReport_WhenWorkersAndRecurringTasksExist_ContainsSummaryAndNames()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> recurringExecuted = TaskManagerTestHost.CreateCompletionSource<bool>();

        IWorkerHandle worker = manager.ScheduleWorker(
            "worker.report",
            "group-report",
            (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { RetainFor = TimeSpan.FromMinutes(1) });

        IRecurringHandle recurring = manager.ScheduleRecurring(
            "recurring.report",
            TimeSpan.FromMilliseconds(50),
            cancellationToken =>
            {
                _ = recurringExecuted.TrySetResult(true);
                return ValueTask.CompletedTask;
            },
            new RecurringOptions
            {
                Jitter = TimeSpan.Zero,
                NonReentrant = false
            });

        _ = await recurringExecuted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await TaskManagerTestHost.WaitUntilAsync(() => worker.TotalRuns == 1, TimeSpan.FromSeconds(15));

        string report = manager.GenerateReport();

        Assert.Contains("TaskManager:", report);
        Assert.Contains("recurring.report", report);
        Assert.Contains("Workers by Group:", report);
        Assert.Contains("Recurring:", report);
        Assert.Contains("group-report", report);
        Assert.Contains("worker.report", manager.GetWorkers(runningOnly: false).Select(static workerHandle => workerHandle.Name));
        Assert.True(manager.AverageWorkerUptime >= 0);
        Assert.True(manager.AverageRecurringExecutionTime >= 0);

        manager.CancelRecurring(recurring.Name);
    }

    [Fact]
    public void Dispose_WhenCalled_ClearsTrackedStateAndRejectsScheduling()
    {
        TaskManager manager = this.CreateManager();

        _ = manager.ScheduleRecurring(
            "recurring.dispose",
            TimeSpan.FromMilliseconds(50),
            _ => ValueTask.CompletedTask,
            new RecurringOptions
            {
                Jitter = TimeSpan.Zero,
                NonReentrant = false
            });

        _ = manager.ScheduleWorker(
            "worker.dispose",
            "group-dispose",
            (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { RetainFor = TimeSpan.FromMinutes(1) });

        manager.Dispose();

        Assert.Empty(manager.GetRecurring());
        Assert.Empty(manager.GetWorkers(runningOnly: false));
        _ = Assert.Throws<ObjectDisposedException>(() => manager.ScheduleWorker("after-dispose", "group", (_, _) => ValueTask.CompletedTask));
        _ = Assert.Throws<ObjectDisposedException>(() => manager.ScheduleRecurring("after-dispose", TimeSpan.FromMilliseconds(10), _ => ValueTask.CompletedTask));
    }

    [Fact]
    public async Task ScheduleWorker_WhenStateOverloadUsed_ExecutesAndUpdatesMetrics()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<int> tcs = TaskManagerTestHost.CreateCompletionSource<int>();

        manager.ScheduleWorker(
            name: "test.background.work",
            work: static state =>
            {
                var (t, val) = state;
                t.TrySetResult(val);
            },
            state: (Tcs: tcs, Value: 42)
        );

        int result = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(42, result);

        // Verify that global metrics/Title were updated
        Assert.True(manager.Title.Contains("Workers:"));
    }

    [Fact]
    public async Task ScheduleWorker_WhenStartedDisabled_LogsAggregatedDispatcherMessage()
    {
        using TaskManager manager = this.CreateManager();
        List<KeyValuePair<string, object?>> events = [];

        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(
            new DelegateObserver<KeyValuePair<string, object?>>(ev =>
            {
                lock (events)
                {
                    events.Add(ev);
                }
            }),
            name => name == DiagnosticsEvents.Tasks.Dispatcher);

        for (int i = 0; i < 4; i++)
        {
            _ = manager.ScheduleWorker(
                $"worker.batch.{i}",
                "group-batch-test",
                (_, _) => ValueTask.CompletedTask,
                new WorkerOptions { Tag = "batch-test", RetainFor = TimeSpan.Zero });
        }

        // The aggregated message is written by a pool task that waits 100 ms before flushing, so wait for it
        // instead of assuming it is there after a fixed delay (a busy thread pool can delay it for much longer).
        await TaskManagerTestHost.WaitUntilAsync(() => AggregatedStartLogs(events).Sum(AggregatedStartCount) >= 4, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        lock (events)
        {
            List<DiagnosticLog> batchLogs = AggregatedStartLogs(events);
            Assert.NotEmpty(batchLogs);
            Assert.Equal(4, batchLogs.Sum(AggregatedStartCount));
            Assert.True(batchLogs.Count < 4, "The four worker starts must be reported as an aggregate, not one message per worker.");

            DiagnosticLog log = batchLogs[0];
            Assert.Contains("group=group-batch-test", log.Message);
            Assert.Contains("priority=normal", log.Message);
            Assert.Contains("tag=batch-test", log.Message);

            List<KeyValuePair<string, object?>> startedLogs = events.Where(ev => ev.Key == DiagnosticsEvents.Tasks.Started).ToList();
            Assert.Empty(startedLogs);
        }

        await TaskManagerTestHost.WaitUntilAsync(() => manager.GetWorkers(runningOnly: false, group: "group-batch-test").Count == 0, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    private static List<DiagnosticLog> AggregatedStartLogs(List<KeyValuePair<string, object?>> events)
    {
        lock (events)
        {
            return [.. events
                .Where(ev => ev.Key == DiagnosticsEvents.Tasks.Dispatcher && ev.Value is DiagnosticLog)
                .Select(ev => (DiagnosticLog)ev.Value!)
                .Where(log => log.Message.Contains("workers-started", StringComparison.Ordinal) && log.Message.Contains("group=group-batch-test", StringComparison.Ordinal))];
        }
    }

    private static int AggregatedStartCount(DiagnosticLog log)
    {
        const string Marker = "count=";
        int start = log.Message.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length;
        int end = log.Message.IndexOf(' ', start);
        return int.Parse(log.Message.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task ScheduleWorker_WhenStartedEnabled_LogsDetailedStartMessagesOnly()
    {
        using TaskManager manager = this.CreateManager();
        List<KeyValuePair<string, object?>> events = [];

        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(
            new DelegateObserver<KeyValuePair<string, object?>>(ev =>
            {
                lock (events)
                {
                    events.Add(ev);
                }
            }),
            name => name == DiagnosticsEvents.Tasks.Started || name == DiagnosticsEvents.Tasks.Dispatcher);

        for (int i = 0; i < 4; i++)
        {
            _ = manager.ScheduleWorker(
                $"worker.batch.{i}",
                "group-batch-test",
                (_, _) => ValueTask.CompletedTask,
                new WorkerOptions { Tag = "batch-test", RetainFor = TimeSpan.Zero });
        }

        await Task.Delay(250).ConfigureAwait(false);

        lock (events)
        {
            List<DiagnosticLog> startedLogs = events
                .Where(ev => ev.Key == DiagnosticsEvents.Tasks.Started)
                .Select(ev => (DiagnosticLog)ev.Value!)
                .Where(log => log.Message.Contains("group-batch-test"))
                .ToList();
            Assert.Equal(4, startedLogs.Count);
            foreach (DiagnosticLog log in startedLogs)
            {
                Assert.Contains("worker-start", log.Message);
            }

            KeyValuePair<string, object?> batchLog = events.FirstOrDefault(ev => ev.Key == DiagnosticsEvents.Tasks.Dispatcher && ev.Value is DiagnosticLog log && log.Message.Contains("workers-started") && log.Message.Contains("group-batch-test"));
            Assert.Null(batchLog.Value);
        }

        await TaskManagerTestHost.WaitUntilAsync(() => manager.GetWorkers(runningOnly: false, group: "group-batch-test").Count == 0, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    private sealed class DelegateObserver<T>(Action<T> onNext) : IObserver<T>
    {
        private readonly Action<T> _onNext = onNext;

        public void OnNext(T value) => _onNext(value);
        public void OnError(Exception error) { }
        public void OnCompleted() { }
    }

    [Theory]
    [InlineData(51_840_000_000_000L)] // 60 days, past the ~49.7-day limit of Task.Delay.
    [InlineData(long.MaxValue)]       // TimeSpan.MaxValue.
    public async Task ScheduleRecurring_WhenIntervalExceedsDelayLimit_WaitsWithoutRunningOrFailing(long intervalTicks)
    {
        using TaskManager manager = this.CreateManager();
        int runs = 0;

        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.long.interval",
            TimeSpan.FromTicks(intervalTicks),
            cancellationToken =>
            {
                _ = Interlocked.Increment(ref runs);
                return ValueTask.CompletedTask;
            },
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false });

        await Task.Delay(500);

        Assert.Equal(0, Volatile.Read(ref runs));
        Assert.Equal(0, handle.ConsecutiveFailures);
        Assert.Equal(0, manager.RecurringErrorCount);

        manager.CancelRecurring("recurring.long.interval");
    }

    [Fact]
    public async Task ScheduleRecurring_WhenExecutionTimeoutExceedsTimerLimit_RunsWorkWithoutFailing()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> executed = TaskManagerTestHost.CreateCompletionSource<bool>();

        // 60 days is past the ~49.7-day limit of CancellationTokenSource.CancelAfter.
        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.execution.timeout.long",
            TimeSpan.FromMilliseconds(20),
            cancellationToken =>
            {
                _ = executed.TrySetResult(true);
                return ValueTask.CompletedTask;
            },
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false, ExecutionTimeout = TimeSpan.FromDays(60) });

        _ = await executed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await TaskManagerTestHost.WaitUntilAsync(() => handle.TotalRuns > 0 && !handle.IsRunning, TimeSpan.FromSeconds(15));

        Assert.Equal(0, handle.ConsecutiveFailures);
        Assert.Equal(0, manager.RecurringErrorCount);

        manager.CancelRecurring("recurring.execution.timeout.long");
    }

    [Fact]
    public async Task CancelRecurring_WhenCancelledMidRun_HandleNoLongerReportsRunning()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> started = TaskManagerTestHost.CreateCompletionSource<bool>();

        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.cancel.midrun",
            TimeSpan.FromMilliseconds(20),
            async cancellationToken =>
            {
                _ = started.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            },
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false });

        _ = await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await TaskManagerTestHost.WaitUntilAsync(() => handle.IsRunning, TimeSpan.FromSeconds(15));

        manager.CancelRecurring("recurring.cancel.midrun");

        await TaskManagerTestHost.WaitUntilAsync(() => !handle.IsRunning, TimeSpan.FromSeconds(5));
        Assert.False(handle.IsRunning);
    }

    [Fact]
    public void Dispose_WhenRecurringHandleWasDisposed_DoesNotThrow()
    {
        TaskManager manager = this.CreateManager();
        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.disposed.handle",
            TimeSpan.FromSeconds(1),
            _ => ValueTask.CompletedTask,
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false });

        handle.Dispose();

        Exception? ex = Record.Exception(manager.Dispose);
        Assert.Null(ex);
    }

    [Fact]
    public void CancelRecurring_WhenRecurringHandleWasDisposed_DoesNotThrow()
    {
        using TaskManager manager = this.CreateManager();
        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.disposed.cancel",
            TimeSpan.FromSeconds(1),
            _ => ValueTask.CompletedTask,
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false });

        handle.Dispose();

        Exception? ex = Record.Exception(() => manager.CancelRecurring("recurring.disposed.cancel"));
        Assert.Null(ex);
    }

    [Fact]
    public async Task RecurringBackoff_WhenShiftedBaseOverflowsInt_DoesNotThrow()
    {
        using TaskManager manager = this.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromSeconds(5),
            DynamicAdjustmentEnabled = false,
            BackoffBaseInterval = TimeSpan.FromHours(1),
            BackoffMaxPower = 16
        });

        // 3_600_000 ms << 16 wraps to a negative int, which used to reach Csprng.GetInt32 as a negative bound.
        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.backoff.overflow",
            TimeSpan.FromHours(1),
            _ => ValueTask.CompletedTask,
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false, FailuresBeforeBackoff = 1 });

        Type stateType = handle.GetType();
        MethodInfo markFailure = stateType.GetMethod("MarkFailure", BindingFlags.Public | BindingFlags.Instance)!;
        for (int i = 0; i < 20; i++)
        {
            _ = markFailure.Invoke(handle, null);
        }

        MethodInfo backoff = typeof(TaskManager).GetMethod("RECURRING_BACKOFF_ASYNC", BindingFlags.NonPublic | BindingFlags.Instance)!;
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(200));

        Exception? ex = await Record.ExceptionAsync(async () =>
            await ((ValueTask)backoff.Invoke(manager, [handle, cts.Token])!).ConfigureAwait(false));

        Assert.Null(ex);
    }

    [Fact]
    public async Task ScheduleRecurring_WhenPausedAcrossOneTick_ResumesOnNextSingleInterval()
    {
        using TaskManager manager = this.CreateManager();
        int runs = 0;
        TaskCompletionSource<bool> firstRun = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<bool> secondRun = TaskManagerTestHost.CreateCompletionSource<bool>();
        IRecurringHandle? handle = null;

        handle = manager.ScheduleRecurring(
            "recurring.pause.single.skip",
            TimeSpan.FromMilliseconds(300),
            cancellationToken =>
            {
                int count = Interlocked.Increment(ref runs);
                if (count == 1)
                {
                    manager.PauseRecurring("recurring.pause.single.skip");
                    _ = firstRun.TrySetResult(true);
                }
                else if (count == 2)
                {
                    _ = secondRun.TrySetResult(true);
                }
                return ValueTask.CompletedTask;
            },
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false });

        // Wait for run 1 at ~300ms (which pauses the job).
        _ = await firstRun.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Sleep past the ~600ms skipped tick (~380ms -> t~680ms), then resume before ~900ms.
        await Task.Delay(380);
        manager.ResumeRecurring(handle.Name);

        // With single-step advance in finally, run 2 fires at ~900ms (~220ms after resume).
        // With the double-advance bug, next jumped to ~1200ms so waiting 400ms (~1080ms) times out.
        _ = await secondRun.Task.WaitAsync(TimeSpan.FromMilliseconds(400));
        manager.CancelRecurring(handle.Name);
    }

    [Fact]
    public async Task ScheduleRecurring_WhenDelegateThrows_IncrementsRecurringErrorCount()
    {
        using TaskManager manager = this.CreateManager();

        IRecurringHandle handle = manager.ScheduleRecurring(
            "recurring.throw.count",
            TimeSpan.FromMilliseconds(20),
            _ => ValueTask.FromException(new InvalidOperationException("boom")),
            new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false, FailuresBeforeBackoff = 10 });

        await TaskManagerTestHost.WaitUntilAsync(() => handle.ConsecutiveFailures >= 2, TimeSpan.FromSeconds(10));
        manager.CancelRecurring(handle.Name);

        Assert.True(manager.RecurringErrorCount >= 2, $"Expected RecurringErrorCount >= 2, got {manager.RecurringErrorCount}");
    }

    [Fact]
    public async Task ScheduleRecurring_WhenFirstRunBlocksSynchronously_ReturnsBeforeRunCompletes()
    {
        // A busy-wait threshold above the interval turns the first wait into a synchronous spin,
        // so the first run is reached without any await on the way.
        using TaskManager manager = this.CreateManager(CreateBusyWaitFirstRunOptions());
        using ManualResetEventSlim releaseRun = new(initialState: false);
        TaskCompletionSource<bool> entered = TaskManagerTestHost.CreateCompletionSource<bool>();

        Task<IRecurringHandle> schedule = Task.Factory.StartNew(
            () => manager.ScheduleRecurring(
                "recurring.sync-first-run",
                TimeSpan.FromMilliseconds(1),
                cancellationToken =>
                {
                    _ = entered.TrySetResult(true);
                    _ = releaseRun.Wait(TimeSpan.FromSeconds(15));
                    return ValueTask.CompletedTask;
                },
                new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false }),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        try
        {
            IRecurringHandle handle = await schedule.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.False(releaseRun.IsSet);
            manager.CancelRecurring(handle.Name);
        }
        finally
        {
            releaseRun.Set();
        }
    }

    [Fact]
    public async Task ScheduleRecurring_WhenSyncWorkOverrunsInterval_ReturnsAndKeepsRunning()
    {
        using TaskManager manager = this.CreateManager(CreateBusyWaitFirstRunOptions());

        Task<IRecurringHandle> schedule = Task.Factory.StartNew(
            () => manager.ScheduleRecurring(
                "recurring.sync-overrun",
                TimeSpan.FromMilliseconds(1),
                _ =>
                {
                    Thread.Sleep(2);
                    return ValueTask.CompletedTask;
                },
                new RecurringOptions { Jitter = TimeSpan.Zero, NonReentrant = false }),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        IRecurringHandle handle = await schedule.WaitAsync(TimeSpan.FromSeconds(5));
        await TaskManagerTestHost.WaitUntilAsync(() => handle.TotalRuns >= 3, TimeSpan.FromSeconds(10));

        manager.CancelRecurring(handle.Name);
    }

    private static TaskManagerOptions CreateBusyWaitFirstRunOptions() => new()
    {
        CleanupInterval = TimeSpan.FromSeconds(5),
        DynamicAdjustmentEnabled = false,
        MaxWorkers = 8,
        BusyWaitThreshold = TimeSpan.FromMilliseconds(50)
    };
}
