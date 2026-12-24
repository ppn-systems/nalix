// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Nalix.Benchmarks.Shared;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Time;

namespace Nalix.Network.Benchmarks.Time;

/// <summary>
/// The scaling of a stopwatch reading alone, on a machine that is up for minutes and for days, with the frequency
/// passed as the clock passes it.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
public class StopwatchScalingBenchmarks
{
    [Params(300_000_000_000L, 300_000_000_000_000L)]
    public long Elapsed { get; set; }

    [Benchmark]
    public long ToDateTimeTicks() => Clock.ScaleStopwatchTicksToDateTimeTicks(this.Elapsed, Stopwatch.Frequency);

    [Benchmark]
    public long ToMicros() => DatagramEngine.ScaleTimestampToMicros(this.Elapsed, Stopwatch.Frequency);
}
