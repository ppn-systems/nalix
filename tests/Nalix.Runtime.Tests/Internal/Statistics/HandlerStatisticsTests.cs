// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Runtime.Internal.Statistics;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Statistics;

public sealed class HandlerStatisticsTests
{
    [Fact]
    public void Record_FromManyThreads_LosesNoCount()
    {
        const int Threads = 8;
        const int PerThread = 20_000;
        HandlerStatistics statistics = new(1, "Controller.Method");

        _ = Parallel.For(0, Threads, new ParallelOptions { MaxDegreeOfParallelism = Threads }, t =>
        {
            for (int i = 1; i <= PerThread; i++)
            {
                statistics.Record(i);
            }
        });

        Assert.Equal(Threads * PerThread, statistics.Executions);
        Assert.Equal(Threads * (PerThread * (PerThread + 1L) / 2), statistics.TotalTicks);
        Assert.Equal(PerThread, statistics.MaxTicks);
    }

    /// <summary>
    /// Each run is longer than the last and in a higher bucket, so a bucket counted before the maximum is written
    /// would show a run longer than the maximum.
    /// </summary>
    [Fact]
    public void CopyCounts_WhileTimesRise_NeverHoldsARunAboveTheMaximum()
    {
        const int Handlers = 20_000;
        HandlerStatistics[] handlers = [.. Enumerable.Range(0, Handlers).Select(_ => new HandlerStatistics(1, "Controller.Method"))];
        int current = 0;
        Thread writer = new(() =>
        {
            for (; current < Handlers; Volatile.Write(ref current, current + 1))
            {
                for (int exponent = 3; exponent < 29; exponent++)
                {
                    handlers[current].Record(1L << exponent);
                }
            }
        });
        writer.Start();

        long[] counts = new long[LatencyHistogram.BucketCount];
        int index;
        while ((index = Volatile.Read(ref current)) < Handlers)
        {
            _ = handlers[index].CopyCounts(counts);
            long max = handlers[index].MaxTicks;

            int highest = Array.FindLastIndex(counts, count => count != 0);
            Assert.True(highest < 0 || LatencyHistogram.LowerBound(highest) <= max, $"bucket {highest} counted, max {max}");
        }

        writer.Join();
    }
}
