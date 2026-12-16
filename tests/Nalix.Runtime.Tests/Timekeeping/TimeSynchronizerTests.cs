// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Framework.Injection;
using Nalix.Framework.Tasks;
using Nalix.Runtime.Timekeeping;
using Xunit;

namespace Nalix.Runtime.Tests.Timekeeping;

public sealed class TimeSynchronizerTests : IDisposable
{
    private readonly TimeSynchronizer _synchronizer;

    public TimeSynchronizerTests()
    {
        _synchronizer = new TimeSynchronizer();
    }

    [Fact]
    public void IsRunning_Initially_IsFalse()
    {
        Assert.False(_synchronizer.IsRunning);
    }

    [Fact]
    public void Activate_WhenCalled_StartsLoop()
    {
        _synchronizer.Activate();
        Assert.True(_synchronizer.IsRunning);
        Assert.True(_synchronizer.IsTimeSyncEnabled);
    }

    [Fact]
    public void Deactivate_AfterActivate_StopsLoop()
    {
        _synchronizer.Activate();
        _synchronizer.Deactivate();
        Assert.False(_synchronizer.IsRunning);
        Assert.False(_synchronizer.IsTimeSyncEnabled);
    }

    [Fact]
    public async Task Activate_WithShortPeriod_RaisesTimeSynchronizedPeriodically()
    {
        _synchronizer.Period = TimeSpan.FromMilliseconds(50);
        int tickCount = 0;
        TaskCompletionSource threeTicks = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _synchronizer.TimeSynchronized += tick =>
        {
            if (Interlocked.Increment(ref tickCount) >= 3)
            {
                _ = threeTicks.TrySetResult();
            }
        };

        _synchronizer.Activate();

        // Wait (bounded) for a few ticks
        _ = await Task.WhenAny(threeTicks.Task, Task.Delay(TimeSpan.FromSeconds(10)));

        _synchronizer.Deactivate();

        Assert.True(tickCount >= 3, $"Expected at least 3 ticks, got {tickCount}");
    }

    [Fact]
    public void Period_WhenChangedWhileRunning_KeepsLoopRunningWithNewPeriod()
    {
        _synchronizer.Activate();
        _synchronizer.Period = TimeSpan.FromMilliseconds(100);
        
        Assert.True(_synchronizer.IsRunning);
        Assert.Equal(TimeSpan.FromMilliseconds(100), _synchronizer.Period);
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.999)]
    public void Period_WhenBelowOneMillisecond_ThrowsArgumentOutOfRangeException(double milliseconds)
    {
        // PeriodicTimer rejects these, which used to stop the loop silently on the next Activate.
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => _synchronizer.Period = TimeSpan.FromMilliseconds(milliseconds));
        Assert.Equal(TimeSynchronizer.DefaultPeriod, _synchronizer.Period);
    }

    [Fact]
    public void Period_WhenAbovePeriodicTimerMaximum_ThrowsArgumentOutOfRangeException()
    {
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => _synchronizer.Period = TimeSpan.FromMilliseconds(0xFFFFFFFFL));
    }

    [Fact]
    public void Period_AtPeriodicTimerLimits_IsAccepted()
    {
        _synchronizer.Period = TimeSpan.FromMilliseconds(0xFFFFFFFEL);
        Assert.Equal(TimeSpan.FromMilliseconds(0xFFFFFFFEL), _synchronizer.Period);

        _synchronizer.Period = TimeSpan.FromMilliseconds(1);
        Assert.Equal(TimeSpan.FromMilliseconds(1), _synchronizer.Period);
    }

    [Fact]
    public async Task Activate_AfterQuickDeactivateWhilePreviousLoopIsStillExiting_StaysRunning()
    {
        _synchronizer.Period = TimeSpan.FromMilliseconds(10);

        using ManualResetEventSlim releaseFirstLoop = new(false);
        TaskCompletionSource firstLoopEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _synchronizer.TimeSynchronized += tick =>
        {
            // Hold the first loop inside its first tick so Deactivate/Activate happen before it can exit.
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = firstLoopEntered.TrySetResult();
                _ = releaseFirstLoop.Wait(TimeSpan.FromSeconds(10));
            }
        };

        _synchronizer.Activate();
        await firstLoopEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        IWorkerHandle[] firstLoopWorkers = [.. GetRunningSyncWorkers()];

        _synchronizer.Deactivate();
        _synchronizer.Activate();
        Assert.True(_synchronizer.IsRunning);

        // Let the cancelled first loop finish and wait until it has fully exited.
        releaseFirstLoop.Set();
        await WaitUntilAsync(() => firstLoopWorkers.All(w => !w.IsRunning));

        // The new loop keeps ticking...
        int ticksAfterExit = Volatile.Read(ref calls);
        await WaitUntilAsync(() => Volatile.Read(ref calls) > ticksAfterExit);

        // ...so the synchronizer must still report it as running.
        Assert.True(_synchronizer.IsTimeSyncEnabled);
        Assert.True(_synchronizer.IsRunning, "The exit of the cancelled loop must not mark the new loop as stopped.");
    }

    [Fact]
    public async Task Period_WhenChangedWhileATickIsStillRunning_KeepsTicking()
    {
        _synchronizer.Period = TimeSpan.FromMilliseconds(10);

        using ManualResetEventSlim releaseFirstTick = new(false);
        TaskCompletionSource firstTickEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _synchronizer.TimeSynchronized += tick =>
        {
            // Keep the first loop busy for longer than a restart used to wait for it to stop.
            if (Interlocked.Increment(ref calls) == 1)
            {
                _ = firstTickEntered.TrySetResult();
                _ = releaseFirstTick.Wait(TimeSpan.FromSeconds(10));
            }
        };

        _synchronizer.Activate();
        await firstTickEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        _synchronizer.Period = TimeSpan.FromMilliseconds(20);
        await Task.Delay(200);
        releaseFirstTick.Set();

        int ticksAfterRelease = Volatile.Read(ref calls);
        await WaitUntilAsync(() => Volatile.Read(ref calls) > ticksAfterRelease);

        Assert.True(_synchronizer.IsTimeSyncEnabled);
        Assert.True(_synchronizer.IsRunning, "Changing Period while a tick is running must not leave the synchronizer stopped.");
    }

    [Fact]
    public void Dispose_AfterActivate_StopsLoop()
    {
        _synchronizer.Activate();
        _synchronizer.Dispose();
        
        Assert.False(_synchronizer.IsRunning);
    }

    public void Dispose()
    {
        _synchronizer.Dispose();
    }

    private static IEnumerable<IWorkerHandle> GetRunningSyncWorkers()
        => InstanceManager.Instance.GetOrCreateInstance<TaskManager>()
                                   .GetWorkers(runningOnly: true, group: TaskNaming.Tags.Time)
                                   .Where(w => w.Name == $"{TaskNaming.Tags.Time}.{TaskNaming.Tags.Sync}");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(5, timeout.Token);
        }
    }
}
