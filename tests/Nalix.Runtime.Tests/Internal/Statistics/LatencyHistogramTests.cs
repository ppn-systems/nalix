// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Runtime.Internal.Statistics;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Statistics;

public sealed class LatencyHistogramTests
{
    [Fact]
    public void IndexOf_AtEveryBucketEdge_ChangesBucketExactlyThere()
    {
        for (int i = 1; i < LatencyHistogram.BucketCount; i++)
        {
            long lower = LatencyHistogram.LowerBound(i);

            Assert.Equal(i, LatencyHistogram.IndexOf(lower));
            Assert.Equal(i - 1, LatencyHistogram.IndexOf(lower - 1));
        }
    }

    [Theory]
    [InlineData(0L, 0)]
    [InlineData(-1L, 0)]
    [InlineData(7L, 0)]
    [InlineData(1L << 29, LatencyHistogram.BucketCount - 1)]
    [InlineData(long.MaxValue, LatencyHistogram.BucketCount - 1)]
    public void IndexOf_OutsideTheRange_UsesTheEndBuckets(long ticks, int expected)
        => Assert.Equal(expected, LatencyHistogram.IndexOf(ticks));

    [Theory]
    [InlineData(50, 500_000L)]
    [InlineData(95, 950_000L)]
    [InlineData(99, 990_000L)]
    public void Percentile_OfEvenlySpreadTimes_IsWithinAQuarter(int percent, long expected)
    {
        long[] counts = new long[LatencyHistogram.BucketCount];
        for (int i = 1; i <= 1000; i++)
        {
            counts[LatencyHistogram.IndexOf(i * 1000L)]++;
        }

        long estimate = LatencyHistogram.Percentile(counts, percent, maxTicks: 1_000_000)!.Value;

        Assert.InRange(estimate, expected * 3 / 4, expected * 5 / 4);
    }

    [Fact]
    public void Percentile_WithNothingCounted_ReturnsNull()
        => Assert.Null(LatencyHistogram.Percentile(new long[LatencyHistogram.BucketCount], 50, maxTicks: 0));

    [Fact]
    public void Percentile_InTheOverflowBucket_ReturnsItsLowerEdge()
    {
        long[] counts = new long[LatencyHistogram.BucketCount];
        counts[^1] = 1;

        Assert.Equal(1L << 29, LatencyHistogram.Percentile(counts, 99, maxTicks: long.MaxValue));
    }
}
