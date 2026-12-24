// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>
/// The execution statistics of one pipeline: one <see cref="HandlerStatistics"/> per handler slot, from which the
/// pipeline totals are derived, and the recent window the percentiles of a report cover.
/// </summary>
/// <remarks>
/// The window is kept as two snapshots of the bucket counts. A report that finds the newer one older than
/// <see cref="s_rotation"/> drops the older one and takes a new one, so while reports are read the window is between
/// one and two rotations long. Nothing is done for it in the packet path.
/// </remarks>
internal sealed class DispatchStatistics
{
    private static readonly TimeSpan s_rotation = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private readonly StripedCounter _started = new();
    private readonly Dictionary<HandlerStatistics, Baseline> _baselines = [];

    private HandlerStatistics[] _handlers;
    private TimeProvider _clock = TimeProvider.System;
    private long _olderTimestamp;
    private long _newerTimestamp;

    public DispatchStatistics()
    {
        this.Untracked = new HandlerStatistics(0, string.Empty, string.Empty);
        _handlers = [this.Untracked];
        _olderTimestamp = _newerTimestamp = _clock.GetTimestamp();
    }

    /// <summary>Gets the statistics of executions that do not come from a handler slot. They are part of the totals only.</summary>
    public HandlerStatistics Untracked { get; }

    /// <summary>Gets or sets the clock of the recent window. Setting it starts the window again.</summary>
    public TimeProvider Clock
    {
        get => _clock;
        set
        {
            lock (_lock)
            {
                _clock = value;
                _olderTimestamp = _newerTimestamp = value.GetTimestamp();
                _baselines.Clear();
            }
        }
    }

    /// <summary>Gets the number of executions that have started and not finished.</summary>
    public long ActiveExecutions(long completed) => Math.Max(0, _started.Sum() - completed);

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

    /// <summary>Removes a handler slot whose registration was rolled back.</summary>
    public void Untrack(HandlerStatistics handler)
    {
        lock (_lock)
        {
            Volatile.Write(ref _handlers, Array.FindAll(_handlers, h => !ReferenceEquals(h, handler)));
        }
    }

    /// <summary>Sums the handlers.</summary>
    public void ReadTotals(out long active, out long executions, out long totalTicks, out long maxTicks)
    {
        executions = 0;
        totalTicks = 0;
        maxTicks = 0;

        // Finished executions are read before started ones, so the difference is never too small.
        foreach (HandlerStatistics handler in Volatile.Read(ref _handlers))
        {
            executions += handler.Executions;
            totalTicks += handler.TotalTicks;
            maxTicks = Math.Max(maxTicks, handler.MaxTicks);
        }

        active = this.ActiveExecutions(executions);
    }

    /// <summary>Collects the figures of a report and rotates the recent window when it is due.</summary>
    public DispatchStatisticsReport Capture()
    {
        lock (_lock)
        {
            long now = _clock.GetTimestamp();
            bool rotate = _clock.GetElapsedTime(_newerTimestamp, now) >= s_rotation;
            if (rotate)
            {
                _olderTimestamp = _newerTimestamp;
                _newerTimestamp = now;
            }

            HandlerStatistics[] handlers = _handlers;
            Dictionary<string, int> names = new(StringComparer.Ordinal);
            foreach (HandlerStatistics handler in handlers)
            {
                if (!ReferenceEquals(handler, this.Untracked))
                {
                    string name = NameOf(handler);
                    names[name] = names.GetValueOrDefault(name) + 1;
                }
            }

            List<HandlerReport> reports = new(handlers.Length);
            Span<long> current = stackalloc long[LatencyHistogram.BucketCount];
            Span<long> window = stackalloc long[LatencyHistogram.BucketCount];
            long[] pipelineWindow = new long[LatencyHistogram.BucketCount];
            long errors = 0, timeouts = 0, denied = 0, pipelineMax = 0;

            foreach (HandlerStatistics handler in handlers)
            {
                if (!_baselines.TryGetValue(handler, out Baseline? baseline))
                {
                    _baselines.Add(handler, baseline = new Baseline());
                }

                long executions = handler.CopyCounts(current);
                if (rotate)
                {
                    baseline.Rotate(current);
                }

                for (int i = 0; i < window.Length; i++)
                {
                    window[i] = current[i] - baseline.Older[i];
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

                string name = NameOf(handler);
                if (names[name] > 1)
                {
                    name = $"{name} (0x{handler.OpCode:X4})";
                }

                reports.Add(new HandlerReport(
                    name, handler.OpCode, executions, handler.Errors, handler.Timeouts, handler.Denials,
                    handler.TotalTicks, maxTicks,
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
                _clock.GetElapsedTime(_olderTimestamp, now).TotalSeconds,
                [.. reports]);
        }
    }

    private static string NameOf(HandlerStatistics handler)
        => handler.ControllerName.Length == 0 ? handler.MethodName : $"{handler.ControllerName}.{handler.MethodName}";

    /// <summary>The bucket counts of a handler at the last two rotations.</summary>
    private sealed class Baseline
    {
        private long[] _newer = new long[LatencyHistogram.BucketCount];

        public long[] Older { get; private set; } = new long[LatencyHistogram.BucketCount];

        public void Rotate(ReadOnlySpan<long> current)
        {
            (this.Older, _newer) = (_newer, this.Older);
            current.CopyTo(_newer);
        }
    }
}
