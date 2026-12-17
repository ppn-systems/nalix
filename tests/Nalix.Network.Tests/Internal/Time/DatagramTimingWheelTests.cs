// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Environment.Datagrams;
using Nalix.Network.Internal.Time;
using Xunit;

namespace Nalix.Network.Tests.Internal.Time;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class DatagramTimingWheelTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Schedule_WithValidDeadline_FiresTargetAtDeadline()
    {
        DatagramTimingWheel wheel = new("test.dgram.timers");
        wheel.Activate(CancellationToken.None);
        try
        {
            Target target = new();
            long start = DatagramEngine.NowMicros();
            target.Arm(wheel, start + 20_000);

            await target.Fired.Task.WaitAsync(s_timeout);

            Assert.True(DatagramEngine.NowMicros() - start >= 19_000, "the deadline must not fire early");
            Assert.Equal(1, wheel.FiredCount);
        }
        finally
        {
            wheel.Deactivate();
        }
    }

    [Fact]
    public async Task Schedule_WhenRescheduledEarlier_FiresOnceAndDropsTheStaleEntry()
    {
        DatagramTimingWheel wheel = new("test.dgram.timers");
        wheel.Activate(CancellationToken.None);
        try
        {
            Target target = new();
            long now = DatagramEngine.NowMicros();
            target.Arm(wheel, now + 60_000);
            target.Arm(wheel, now + 10_000);

            await target.Fired.Task.WaitAsync(s_timeout);
            await Task.Delay(150);

            Assert.Equal(1, target.Count);
            Assert.True(wheel.StaleSkipCount >= 1);
        }
        finally
        {
            wheel.Deactivate();
        }
    }

    [Fact]
    public async Task Schedule_BeyondOneRevolution_WaitsForItsTick()
    {
        DatagramTimingWheel wheel = new("test.dgram.timers");
        wheel.Activate(CancellationToken.None);
        try
        {
            Target target = new();
            long start = DatagramEngine.NowMicros();
            target.Arm(wheel, start + 1_300_000);

            await target.Fired.Task.WaitAsync(s_timeout);

            Assert.True(DatagramEngine.NowMicros() - start >= 1_290_000, "a deadline more than one revolution away must not fire on the first pass");
            Assert.Equal(1, target.Count);
        }
        finally
        {
            wheel.Deactivate();
        }
    }

    [Fact]
    public async Task Activate_WithNothingScheduled_SleepsAndWakesForTheNextDeadline()
    {
        DatagramTimingWheel wheel = new("test.dgram.timers");
        wheel.Activate(CancellationToken.None);
        try
        {
            // Idle: no tick at all (it used to tick every millisecond).
            await Task.Delay(300);
            Assert.Equal(0, wheel.Iterations);

            // An entry wakes it, and the deadline is still honoured.
            Target target = new();
            long start = DatagramEngine.NowMicros();
            target.Arm(wheel, start + 30_000);
            await target.Fired.Task.WaitAsync(s_timeout);
            Assert.True(DatagramEngine.NowMicros() - start >= 29_000, "the deadline must not fire early");

            // Once the bucket is empty again it goes back to sleep.
            Assert.Equal(0, wheel.EntryCount);
            long iterations = wheel.Iterations;
            await Task.Delay(300);
            Assert.InRange(wheel.Iterations - iterations, 0, 2);
        }
        finally
        {
            wheel.Deactivate();
        }
    }

    [Fact]
    public async Task Deactivate_WhileSleeping_StopsTheWorkerAndCanBeActivatedAgain()
    {
        DatagramTimingWheel wheel = new("test.dgram.timers");
        for (int round = 0; round < 3; round++)
        {
            wheel.Activate(CancellationToken.None);
            await WaitForAsync(() => wheel.IsRunning);

            // Asleep (nothing scheduled): stopping must still end the worker, or host shutdown waits forever.
            wheel.Deactivate();
            await WaitForAsync(() => !wheel.IsRunning);
        }

        // Still works after the restarts.
        wheel.Activate(CancellationToken.None);
        try
        {
            Target target = new();
            target.Arm(wheel, DatagramEngine.NowMicros() + 10_000);
            await target.Fired.Task.WaitAsync(s_timeout);
        }
        finally
        {
            wheel.Deactivate();
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        long deadline = System.Environment.TickCount64 + 5_000;
        while (!condition())
        {
            Assert.True(System.Environment.TickCount64 < deadline, "condition not met in 5 s");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Advance_WhenATargetIsScheduledWhileItsBucketIsProcessed_FiresItOnTheNextTick()
    {
        // Not activated: the test drives the ticks.
        DatagramTimingWheel wheel = new("test.dgram.timers");
        long start = wheel.CurrentTick;

        Target late = new();
        ReentrantTarget trigger = new(() => late.Arm(wheel, 0)); // already due: scheduled at the earliest tick
        trigger.Arm(wheel, (start + 1) * 1000);

        wheel.Advance(start + 1); // processing this bucket schedules `late`
        await trigger.Fired.Task.WaitAsync(s_timeout);
        Assert.Equal(start + 2, late.ScheduledTick);

        wheel.Advance(start + 2);
        await late.Fired.Task.WaitAsync(s_timeout);
    }

    [Fact]
    public async Task Deactivate_WhileABucketIsProcessed_KeepsTheEntryCountAndWakesAfterReactivation()
    {
        DatagramTimingWheel wheel = new("test.dgram.timers");

        // Activated with a cancelled token: the wheel counts as active, but the test drives the ticks.
        using (CancellationTokenSource cancelled = new())
        {
            await cancelled.CancelAsync();
            wheel.Activate(cancelled.Token);
        }

        long start = wheel.CurrentTick;
        ReentrantTarget trigger = new(wheel.Deactivate); // stops the wheel after its entry was taken from the bucket
        trigger.Arm(wheel, (start + 1) * 1000);

        wheel.Advance(start + 1);
        await trigger.Fired.Task.WaitAsync(s_timeout);

        Assert.Equal(0, wheel.EntryCount);

        // After a restart the next deadline must still wake the sleeping worker.
        wheel.Activate(CancellationToken.None);
        try
        {
            Target target = new();
            target.Arm(wheel, DatagramEngine.NowMicros() + 10_000);
            await target.Fired.Task.WaitAsync(s_timeout);
        }
        finally
        {
            wheel.Deactivate();
        }
    }

    /// <summary>Runs an action the first time the wheel reads its tick, i.e. in the middle of processing its bucket.</summary>
    private sealed class ReentrantTarget(Action onRead) : DatagramTimingWheel.ITarget
    {
        private long _tick = long.MaxValue;
        private int _read;

        public TaskCompletionSource Fired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long ScheduledTick
        {
            get
            {
                if (Interlocked.Exchange(ref _read, 1) == 0)
                {
                    onRead();
                }

                return Volatile.Read(ref _tick);
            }
        }

        public void Arm(DatagramTimingWheel wheel, long deadlineMicros)
        {
            long tick = wheel.ToTick(deadlineMicros);
            Volatile.Write(ref _tick, tick);
            wheel.Schedule(this, tick);
        }

        public void Execute() => _ = this.Fired.TrySetResult();
    }

    private sealed class Target : DatagramTimingWheel.ITarget
    {
        private long _tick = long.MaxValue;
        private int _count;

        public TaskCompletionSource Fired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count => Volatile.Read(ref _count);

        public long ScheduledTick => Volatile.Read(ref _tick);

        public void Arm(DatagramTimingWheel wheel, long deadlineMicros)
        {
            long tick = wheel.ToTick(deadlineMicros);
            Volatile.Write(ref _tick, tick);
            wheel.Schedule(this, tick);
        }

        public void Execute()
        {
            Volatile.Write(ref _tick, long.MaxValue);
            _ = Interlocked.Increment(ref _count);
            _ = this.Fired.TrySetResult();
        }
    }
}
