// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

extern alias NalixNetwork;

using System;
using System.Threading;
using Xunit;
using StripedCounter = NalixNetwork::Nalix.Shared.StripedCounter;

namespace Nalix.Network.Tests.Internal.Metrics;

public sealed class StripedCounterTests
{
    [Fact]
    public void Sum_WhenSeveralThreadsCountWhileItIsRead_NeverFallsAndEndsExact()
    {
        const int PerThread = 200_000;
        StripedCounter counter = new();
        Thread[] writers = new Thread[Math.Max(4, System.Environment.ProcessorCount * 2)];
        using Barrier start = new(writers.Length + 1);
        for (int i = 0; i < writers.Length; i++)
        {
            writers[i] = new Thread(() =>
            {
                start.SignalAndWait();
                for (int n = 0; n < PerThread; n++)
                {
                    counter.Increment();
                    counter.Add(2);
                }
            });
            writers[i].Start();
        }

        start.SignalAndWait();
        long last = 0;
        while (Array.Exists(writers, writer => writer.IsAlive))
        {
            long now = counter.Sum();
            Assert.True(now >= last, $"the sum fell from {last} to {now}");
            last = now;
        }

        foreach (Thread writer in writers)
        {
            writer.Join();
        }

        Assert.Equal(writers.Length * PerThread * 3L, counter.Sum());
    }

    [Fact]
    public void Reset_AfterCounting_ReturnsToZero()
    {
        StripedCounter counter = new();
        counter.Add(41);
        counter.Increment();

        counter.Reset();

        Assert.Equal(0, counter.Sum());
    }
}
