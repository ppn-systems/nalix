// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Linq;
using Nalix.Runtime.Internal.Statistics;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Statistics;

/// <summary>Compares the reported percentiles with exact ones worked out by sorting the recorded durations.</summary>
public sealed class DispatchStatisticsAccuracyTests
{
    [Theory]
    [InlineData("constant")]
    [InlineData("uniform")]
    [InlineData("two-peaks")]
    [InlineData("outlier")]
    public void Capture_OfAKnownDistribution_IsWithinTheStatedErrorOfTheExactPercentiles(string distribution)
    {
        long[] durations = Create(distribution);
        DispatchStatistics statistics = new();
        HandlerStatistics handler = new(1, "Controller.Method");
        statistics.Track(handler);

        foreach (long duration in durations)
        {
            handler.Record(duration);
        }

        HandlerReport report = statistics.Capture().Handlers[0];
        long[] sorted = [.. durations.Order()];
        long[] counts = new long[LatencyHistogram.BucketCount];

        Assert.Equal(durations.Length, handler.CopyCounts(counts));
        Assert.Equal(durations.Length, counts.Sum());
        Assert.Equal(durations.Length, report.TotalExecutions);
        Assert.Equal(durations.Sum(), report.TotalTicks);
        Assert.Equal(sorted[^1], report.MaxTicks);
        foreach ((int percent, long estimate) in ((int, long)[])[(50, report.P50Ticks!.Value), (95, report.P95Ticks!.Value), (99, report.P99Ticks!.Value)])
        {
            long exact = sorted[(int)Math.Ceiling(sorted.Length * percent / 100.0) - 1];
            int bucket = LatencyHistogram.IndexOf(exact);

            Assert.InRange(estimate, LatencyHistogram.LowerBound(bucket), LatencyHistogram.LowerBound(bucket + 1) - 1);
            Assert.InRange(estimate, exact * 0.75, exact * 1.25);
        }
    }

    private static long[] Create(string distribution)
    {
        Random random = new(12345);
        return distribution switch
        {
            "constant" => [.. Enumerable.Repeat(123_456L, 5_000)],
            "uniform" => [.. Enumerable.Range(0, 5_000).Select(_ => random.NextInt64(100, 1_000_000))],

            // 20 microseconds for most packets, 2 seconds for one in ten.
            "two-peaks" => [.. Enumerable.Range(0, 5_000).Select(i => i % 10 == 0 ? 20_000_000L : 200L)],
            "outlier" => [.. Enumerable.Range(0, 10_000).Select(i => i == 4_321 ? 100_000_000L : 1_000L)],
            _ => throw new ArgumentOutOfRangeException(nameof(distribution))
        };
    }
}
