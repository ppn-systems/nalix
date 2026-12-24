// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using BenchmarkDotNet.Attributes;
using Nalix.Benchmarks.Shared;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Time;

namespace Nalix.Network.Benchmarks.Time;

/// <summary>The scaling of a stopwatch reading alone, for a short and for a long uptime.</summary>
[Config(typeof(NalixBenchmarkConfig))]
public class StopwatchScalingBenchmarks
{
    private long _frequency = 1_000_000_000;

    [Params(1_000_000_000L, 100_000_000_000_000L)]
    public long Elapsed { get; set; }

    [Benchmark]
    public long ToDateTimeTicks() => Clock.ScaleStopwatchTicksToDateTimeTicks(this.Elapsed, _frequency);

    [Benchmark]
    public long ToMicros() => DatagramEngine.ScaleTimestampToMicros(this.Elapsed, _frequency);
}
