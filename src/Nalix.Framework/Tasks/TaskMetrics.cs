// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Framework.Tasks;

/// <summary>
/// The run, error and timing counters of a <see cref="TaskManager"/>. Every member may be used from any thread.
/// </summary>
internal sealed class TaskMetrics
{
    #region Fields

    private int _workerErrorCount;
    private int _runningWorkerCount;
    private int _peakRunningWorkerCount;
    private int _recurringErrorCount;
    private long _workerWaitTicks;
    private long _workerUptimeTicks;
    private long _workerCompletionCount;
    private long _recurringExecutionTicks;
    private long _recurringExecutionCount;
    private readonly long[] _workerUptimeBuckets = new long[11];

    #endregion Fields

    #region Properties

    /// <summary>Gets the number of workers running now.</summary>
    internal int RunningWorkerCount => Volatile.Read(ref _runningWorkerCount);

    /// <summary>Gets the highest number of workers that ran at the same time.</summary>
    internal int PeakRunningWorkerCount => Volatile.Read(ref _peakRunningWorkerCount);

    /// <summary>Gets the number of worker errors.</summary>
    internal int WorkerErrorCount => Volatile.Read(ref _workerErrorCount);

    /// <summary>Gets the number of recurring job errors.</summary>
    internal int RecurringErrorCount => Volatile.Read(ref _recurringErrorCount);

    /// <summary>Gets the number of worker runs whose uptime was recorded.</summary>
    internal long WorkerCompletionCount => _workerCompletionCount;

    /// <summary>Gets the number of recurring runs whose execution time was recorded.</summary>
    internal long RecurringExecutionCount => _recurringExecutionCount;

    /// <summary>Gets the average worker execution time in milliseconds.</summary>
    internal double AverageWorkerUptime =>
        _workerCompletionCount == 0 ? 0 : _workerUptimeTicks / (double)_workerCompletionCount / Stopwatch.Frequency * 1000;

    /// <summary>Gets the average recurring execution time in milliseconds.</summary>
    internal double AverageRecurringExecutionTime =>
        _recurringExecutionCount == 0 ? 0 : _recurringExecutionTicks / (double)_recurringExecutionCount / Stopwatch.Frequency * 1000;

    /// <summary>Gets the average time between scheduling and start of a worker, in milliseconds.</summary>
    internal double AverageWorkerWaitTime =>
        _workerCompletionCount == 0 ? 0 : (double)_workerWaitTicks / _workerCompletionCount / 10000.0;

    /// <summary>Gets the approximate 95th percentile of the worker execution time in milliseconds.</summary>
    internal double P95WorkerUptime => this.GetUptimePercentile(0.95);

    /// <summary>Gets the approximate 99th percentile of the worker execution time in milliseconds.</summary>
    internal double P99WorkerUptime => this.GetUptimePercentile(0.99);

    #endregion Properties

    #region APIs

    /// <summary>Counts a worker that starts running and raises the peak when needed.</summary>
    internal void WorkerStarted()
    {
        int currentRunning = Interlocked.Increment(ref _runningWorkerCount);
        int peak = Volatile.Read(ref _peakRunningWorkerCount);
        while (currentRunning > peak)
        {
            _ = Interlocked.CompareExchange(ref _peakRunningWorkerCount, currentRunning, peak);
            peak = Volatile.Read(ref _peakRunningWorkerCount);
        }
    }

    /// <summary>Counts a worker that stopped running.</summary>
    internal void WorkerStopped() => _ = Interlocked.Decrement(ref _runningWorkerCount);

    /// <summary>Counts a worker error.</summary>
    internal void WorkerFailed() => _ = Interlocked.Increment(ref _workerErrorCount);

    /// <summary>Counts a recurring job error.</summary>
    internal void RecurringFailed() => _ = Interlocked.Increment(ref _recurringErrorCount);

    /// <summary>Adds the time a worker waited before it started.</summary>
    /// <param name="waitTicks">The wait in <see cref="TimeSpan"/> ticks; ignored unless positive.</param>
    internal void RecordWorkerWait(long waitTicks)
    {
        if (waitTicks > 0)
        {
            _ = Interlocked.Add(ref _workerWaitTicks, waitTicks);
        }
    }

    /// <summary>Records one finished worker run.</summary>
    /// <param name="elapsedTicks">The execution time in <see cref="Stopwatch"/> ticks.</param>
    internal void RecordWorkerRun(long elapsedTicks)
    {
        _ = Interlocked.Increment(ref _workerCompletionCount);
        _ = Interlocked.Add(ref _workerUptimeTicks, elapsedTicks);

        double ms = (double)elapsedTicks / Stopwatch.Frequency * 1000.0;
        int bucketIndex = ms switch
        {
            < 1.0 => 0,
            < 5.0 => 1,
            < 10.0 => 2,
            < 25.0 => 3,
            < 50.0 => 4,
            < 100.0 => 5,
            < 250.0 => 6,
            < 500.0 => 7,
            < 1000.0 => 8,
            < 2500.0 => 9,
            _ => 10
        };
        _ = Interlocked.Increment(ref _workerUptimeBuckets[bucketIndex]);
    }

    /// <summary>Records one finished recurring run.</summary>
    /// <param name="elapsedTicks">The execution time in <see cref="Stopwatch"/> ticks.</param>
    internal void RecordRecurringRun(long elapsedTicks)
    {
        _ = Interlocked.Increment(ref _recurringExecutionCount);
        _ = Interlocked.Add(ref _recurringExecutionTicks, elapsedTicks);
    }

    #endregion APIs

    #region Private Methods

    /// <summary>
    /// Calculates an approximate percentile for worker execution time based on histogram buckets.
    /// </summary>
    /// <param name="percentile">The percentile to calculate (e.g., 0.95 for P95).</param>
    /// <returns>The approximate latency in milliseconds.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    private double GetUptimePercentile(double percentile)
    {
        long[] snapshot = new long[_workerUptimeBuckets.Length];
        long total = 0;

        for (int i = 0; i < snapshot.Length; i++)
        {
            snapshot[i] = Volatile.Read(ref _workerUptimeBuckets[i]);
            total += snapshot[i];
        }

        if (total == 0)
        {
            return 0;
        }

        // Rank of the sample that sits at the percentile (1-based). Rounding down could
        // give 0, which an empty first bucket already satisfies.
        long target = Math.Max(1, (long)Math.Ceiling(total * percentile));
        long accumulated = 0;

        double[] thresholds = [1.0, 5.0, 10.0, 25.0, 50.0, 100.0, 250.0, 500.0, 1000.0, 2500.0, 5000.0];

        for (int i = 0; i < snapshot.Length; i++)
        {
            accumulated += snapshot[i];
            if (accumulated >= target)
            {
                return thresholds[i];
            }
        }

        return thresholds[^1];
    }

    #endregion Private Methods
}
