// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Rates derived from cumulative counters, so history charts show CPU % rather than CPU time. The interval is
/// monotonic: a correction of the wall clock must not change a rate.
/// </summary>
internal sealed class HistoryRates
{
    private const int CpuTime = 0;
    private const int Cores = 1;
    private const int GcPause = 2;
    private const int FirstPerSecond = 3;

    // GC.CollectionCount(0) already counts every collection, since a gen1 or gen2 GC also collects gen0. Adding
    // the gen1 and gen2 counts on top counted one full GC three times.
    private static readonly string[] s_counters =
    [
        "Process.CpuTimeMs",
        "Process.CpuLimitCores",
        "Process.GcTotalPauseMs",
        "Process.TotalAllocatedBytes",
        "Process.Gen0Collections",
        "Buffers.RentCount",
        "Buffers.TotalBytesRented",
        "Dispatch.PipelineMetrics.TotalExecutions",
        "Dispatch.PipelineMetrics.TotalErrors",
    ];

    // In the order of the counters from FirstPerSecond on.
    private static readonly string[] s_perSecond =
    [
        "Process.AllocationBytesPerSecond",
        "Process.GcPerSecond",
        "Buffers.RentsPerSecond",
        "Buffers.BytesRentedPerSecond",
        "Dispatch.ExecutionsPerSecond",
        "Dispatch.ErrorsPerSecond",
    ];

    private double[] _now = new double[s_counters.Length];
    private double[] _previous = new double[s_counters.Length];
    private long? _clock;

    public HistoryRates() => Array.Fill(_previous, double.NaN);

    /// <summary>
    /// Starts a sample: no counter is measured yet, whatever an earlier sample that failed had observed.
    /// </summary>
    public void Begin() => Array.Fill(_now, double.NaN);

    /// <summary>Takes note of a field of the current sample if a rate is derived from it.</summary>
    public void Observe(ReadOnlySpan<char> path, double value)
    {
        for (int i = 0; i < s_counters.Length; i++)
        {
            if (path.SequenceEqual(s_counters[i]))
            {
                _now[i] = value;
                return;
            }
        }
    }

    /// <summary>
    /// Completes the sample: writes the rates that can be computed since the previous one. A rate whose counter is
    /// missing now or was then, or has gone back, is not written.
    /// </summary>
    public void WriteTo(HistoryWriter writer, long monotonicMs)
    {
        double elapsed = _clock is long last ? monotonicMs - last : 0;
        if (elapsed > 0)
        {
            double cores = _now[Cores];
            if (cores > 0 && _now[CpuTime] >= _previous[CpuTime])
            {
                writer.Write("Process.CpuPercent", Math.Clamp((_now[CpuTime] - _previous[CpuTime]) / (elapsed * cores) * 100, 0, 100));
            }

            if (_now[GcPause] >= _previous[GcPause])
            {
                writer.Write("Process.GcPausePercent", Math.Clamp((_now[GcPause] - _previous[GcPause]) / elapsed * 100, 0, 100));
            }

            for (int i = 0; i < s_perSecond.Length; i++)
            {
                double now = _now[FirstPerSecond + i];
                double before = _previous[FirstPerSecond + i];
                if (now >= before)
                {
                    writer.Write(s_perSecond[i], (now - before) * 1000 / elapsed);
                }
            }
        }

        (_now, _previous) = (_previous, _now);
        _clock = monotonicMs;
    }
}
