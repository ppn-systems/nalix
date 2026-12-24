// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Nalix.Benchmarks.Shared;
using Nalix.Benchmarks.Shared.Helpers;
using Nalix.Environment.Time;

namespace Nalix.Network.Benchmarks.Time;

/// <summary>A clock reading, on every thread at the same time. The time is per reading of one thread.</summary>
[Config(typeof(NalixBenchmarkConfig))]
public class ClockBenchmarks
{
    private const int ReadingsPerThread = 1_000_000;

    private WorkerThreads _workers = null!;

    public static IEnumerable<int> ThreadCounts => WorkerThreads.Counts;

    [ParamsSource(nameof(ThreadCounts))]
    public int Threads { get; set; }

    [GlobalSetup]
    public void Setup() => _workers = new WorkerThreads(this.Threads, static _ =>
    {
        long sum = 0;
        for (int i = 0; i < ReadingsPerThread; i++)
        {
            sum += Clock.UnixMillisecondsNow();
        }

        System.GC.KeepAlive(sum > 0 ? null : string.Empty);
    });

    [GlobalCleanup]
    public void Cleanup() => _workers.Dispose();

    [Benchmark(OperationsPerInvoke = ReadingsPerThread)]
    public void UnixMillisecondsNow() => _workers.Run();
}
