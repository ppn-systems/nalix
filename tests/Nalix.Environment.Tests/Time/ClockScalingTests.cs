// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Time;
using Xunit;

namespace Nalix.Environment.Tests.Time;

public sealed class ClockScalingTests
{
    public static TheoryData<long> Frequencies => new() { 10_000_000, 1_000_000_000, 24_000_000, 3_579_545, 1_000_000_000_000, long.MaxValue };

    [Theory]
    [MemberData(nameof(Frequencies))]
    public void ScaleTimestamp_AtTheBorders_EqualsThe128BitResult(long frequency)
    {
        foreach (long timestamp in new[] { 0, 1, frequency - 1, frequency, 100_000_000_000_000, long.MaxValue })
        {
            AssertScales(timestamp, frequency);
        }
    }

    [Fact]
    public void ScaleTimestamp_WithRandomPairs_EqualsThe128BitResult()
    {
        System.Random random = new(20260101);

        for (int i = 0; i < 1_000_000; i++)
        {
            // Shifted so that small and large magnitudes both occur.
            long timestamp = random.NextInt64() >> random.Next(63);
            long frequency = Math.Max(1, random.NextInt64() >> random.Next(63));

            AssertScales(timestamp, frequency);
            // A whole multiple of both units takes the one-division branch.
            AssertScales(timestamp, TimeSpan.TicksPerSecond * random.Next(1, 1_000_000));
        }
    }

    private static void AssertScales(long timestamp, long frequency)
    {
        long dateTimeTicks = unchecked((long)((Int128)timestamp * TimeSpan.TicksPerSecond / frequency));
        long micros = unchecked((long)((Int128)timestamp * 1_000_000 / frequency));

        long actualTicks = Clock.ScaleStopwatchTicksToDateTimeTicks(timestamp, frequency);
        long actualMicros = DatagramEngine.ScaleTimestampToMicros(timestamp, frequency);

        if (actualTicks != dateTimeTicks || actualMicros != micros)
        {
            Assert.Fail($"timestamp={timestamp} frequency={frequency}: ticks {actualTicks}/{dateTimeTicks}, micros {actualMicros}/{micros}");
        }
    }
}
