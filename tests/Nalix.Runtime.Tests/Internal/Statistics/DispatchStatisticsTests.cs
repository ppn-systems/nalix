// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Runtime.Internal.Statistics;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Statistics;

public sealed class DispatchStatisticsTests
{
    private const long Slow = 1_000_000;
    private const long Fast = 1_000;

    [Fact]
    public void Capture_AfterSlowExecutionsLeaveTheWindow_LowersThePercentiles()
    {
        ManualClock clock = new();
        DispatchStatistics statistics = new() { Clock = clock };
        HandlerStatistics handler = new(1, "Controller", "Method");
        statistics.Track(handler);

        Record(handler, Slow, 100);
        DispatchStatisticsReport first = statistics.Capture();
        clock.Advance(TimeSpan.FromSeconds(61));
        DispatchStatisticsReport second = statistics.Capture();
        Record(handler, Fast, 100);
        clock.Advance(TimeSpan.FromSeconds(61));
        DispatchStatisticsReport third = statistics.Capture();

        Assert.InRange(first.P95Ticks, Slow * 3 / 4, Slow * 5 / 4);
        Assert.InRange(second.P95Ticks, Slow * 3 / 4, Slow * 5 / 4);
        Assert.InRange(third.P95Ticks, Fast * 3 / 4, Fast * 5 / 4);
        Assert.InRange(third.Handlers[0].P95Ticks, Fast * 3 / 4, Fast * 5 / 4);
        Assert.Equal(61, third.WindowSeconds, precision: 3);
        Assert.Equal(200, third.Handlers[0].TotalExecutions);
    }

    [Fact]
    public void Capture_WhenReadOften_KeepsTheWindowBetweenOneAndTwoRotations()
    {
        ManualClock clock = new();
        DispatchStatistics statistics = new() { Clock = clock };

        for (int second = 5; second <= 600; second += 5)
        {
            clock.Advance(TimeSpan.FromSeconds(5));

            double window = statistics.Capture().WindowSeconds;

            if (second >= 120)
            {
                Assert.InRange(window, 60, 120);
            }
        }
    }

    [Fact]
    public async Task Capture_FromTwoThreadsWhileRecording_ReportsEveryExecutionAtTheEnd()
    {
        DispatchStatistics statistics = new();
        HandlerStatistics handler = new(1, "Controller", "Method");
        statistics.Track(handler);

        Task writer = Task.Run(() => Record(handler, Fast, 100_000));
        Task Read() => Task.Run(() =>
        {
            while (!writer.IsCompleted)
            {
                _ = statistics.Capture();
            }
        });

        await Task.WhenAll(writer, Read(), Read()).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(100_000, statistics.Capture().Handlers[0].TotalExecutions);
    }

    private static void Record(HandlerStatistics handler, long ticks, int count)
    {
        for (int i = 0; i < count; i++)
        {
            handler.Record(ticks);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan by) => _timestamp += by.Ticks;
    }
}
