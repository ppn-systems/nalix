// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Environment.Diagnostics;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>
/// The execution statistics of one pipeline: one <see cref="HandlerStatistics"/> per handler slot, from which the
/// pipeline totals and the figures of a report are derived.
/// </summary>
internal sealed class DispatchStatistics
{
    private readonly Lock _lock = new();
    private readonly ShardedCounter _started = new();
    private readonly RecentWindow _window = new();

    private HandlerStatistics[] _handlers;

    public DispatchStatistics()
    {
        this.Untracked = new HandlerStatistics(0, string.Empty);
        _handlers = [this.Untracked];
    }

    /// <summary>Gets the statistics of executions that do not come from a handler slot. They are part of the totals only.</summary>
    public HandlerStatistics Untracked { get; }

    /// <summary>Gets or sets the clock of the recent window. Setting it starts the window again.</summary>
    public TimeProvider Clock
    {
        get => _window.Clock;
        set
        {
            lock (_lock)
            {
                _window.Clock = value;
            }
        }
    }

    /// <summary>Counts an execution that starts.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Start() => _started.Increment();

    /// <summary>Adds a handler slot.</summary>
    public void Track(HandlerStatistics handler)
    {
        lock (_lock)
        {
            Volatile.Write(ref _handlers, [.. _handlers, handler]);
        }
    }

    /// <summary>Sums the handlers.</summary>
    /// <remarks>
    /// The finished executions of all handlers are read before the started ones, so the active count also holds the
    /// executions that start during that pass. It is never too small.
    /// </remarks>
    public void ReadTotals(out long active, out long executions, out long totalTicks, out long maxTicks)
    {
        executions = 0;
        totalTicks = 0;
        maxTicks = 0;

        foreach (HandlerStatistics handler in Volatile.Read(ref _handlers))
        {
            // Time, then count, then maximum: see HandlerStatistics.Record.
            totalTicks += handler.TotalTicks;
            executions += handler.Executions;
            maxTicks = Math.Max(maxTicks, handler.MaxTicks);
        }

        active = Math.Max(0, _started.Sum() - executions);
    }

    /// <summary>Collects the figures of a report.</summary>
    public DispatchStatisticsReport Capture()
    {
        lock (_lock)
        {
            TimeSpan windowLength = _window.Advance();

            HandlerStatistics[] handlers = _handlers;
            List<HandlerReport> reports = new(handlers.Length);
            Span<long> window = stackalloc long[LatencyHistogram.BucketCount];
            long[] pipelineWindow = new long[LatencyHistogram.BucketCount];
            long errors = 0, timeouts = 0, denied = 0, pipelineMax = 0;

            foreach (HandlerStatistics handler in handlers)
            {
                // Time, then counts, then maximum: see HandlerStatistics.Record.
                long totalTicks = handler.TotalTicks;
                long executions = handler.CopyCounts(window);
                _window.Restrict(handler, window);
                for (int i = 0; i < window.Length; i++)
                {
                    pipelineWindow[i] += window[i];
                }

                long maxTicks = handler.MaxTicks;
                pipelineMax = Math.Max(pipelineMax, maxTicks);
                errors += handler.Errors;
                timeouts += handler.Timeouts;
                denied += handler.Denials;

                if (executions == 0 || ReferenceEquals(handler, this.Untracked))
                {
                    continue;
                }

                reports.Add(new HandlerReport(
                    handler.Name, handler.OpCode, executions, handler.Errors, handler.Timeouts, handler.Denials,
                    totalTicks, maxTicks,
                    LatencyHistogram.Percentile(window, 50, maxTicks),
                    LatencyHistogram.Percentile(window, 95, maxTicks),
                    LatencyHistogram.Percentile(window, 99, maxTicks)));
            }

            reports.Sort(static (a, b) => b.TotalTicks.CompareTo(a.TotalTicks));

            return new DispatchStatisticsReport(
                errors, timeouts, denied,
                LatencyHistogram.Percentile(pipelineWindow, 50, pipelineMax),
                LatencyHistogram.Percentile(pipelineWindow, 95, pipelineMax),
                LatencyHistogram.Percentile(pipelineWindow, 99, pipelineMax),
                windowLength.TotalSeconds,
                [.. reports]);
        }
    }
}
