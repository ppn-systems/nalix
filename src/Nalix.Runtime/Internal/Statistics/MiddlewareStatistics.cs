// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Environment.Diagnostics;
using Nalix.Runtime.Middleware;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>
/// The counters of one registered middleware. Every pipeline snapshot shares this object, so a rebuild neither resets
/// them nor loses what a packet in flight adds through an older snapshot.
/// </summary>
/// <param name="middlewareType">The type of the middleware.</param>
internal sealed class MiddlewareStatistics(Type middlewareType)
{
    private readonly ShardedCounter _executions = new();
    private readonly ShardedCounter _ticks = new();
    private long _maxTicks;
    private long _errors;

    /// <summary>Records one execution that did not fail.</summary>
    /// <remarks>
    /// Writes the maximum, then the count, then the time, and <see cref="Read"/> reads them in the opposite order, so
    /// an average taken meanwhile stays at or below the maximum.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Record(long ticks)
    {
        // The maximum rarely grows: the plain read keeps its cache line shared between the workers.
        long max = Volatile.Read(ref _maxTicks);
        while (ticks > max)
        {
            long previous = Interlocked.CompareExchange(ref _maxTicks, ticks, max);
            if (previous == max)
            {
                break;
            }

            max = previous;
        }

        _executions.Increment();
        _ticks.Add(ticks);
    }

    /// <summary>Records a failure of the middleware.</summary>
    public void RecordError() => Interlocked.Increment(ref _errors);

    /// <summary>Returns the figures as they are now.</summary>
    public PerMiddlewareMetrics Read()
    {
        long ticks = _ticks.Sum();
        long executions = _executions.Sum();

        return new PerMiddlewareMetrics
        {
            _middlewareType = middlewareType,
            _totalErrors = Interlocked.Read(ref _errors),
            _totalExecutions = executions,
            _totalExecutionTicks = ticks,
            _maxExecutionTicks = Interlocked.Read(ref _maxTicks),
        };
    }
}
