// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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
        HandlerStatistics statistics = new(1, "Controller", "Method");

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
}
