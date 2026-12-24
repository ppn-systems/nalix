// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>
/// The counters of one handler slot. Recording an execution allocates nothing and takes two interlocked writes:
/// one to the handler's total time and one to a histogram bucket. The number of executions is the sum of the buckets.
/// </summary>
/// <param name="opCode">The opcode of the handler.</param>
/// <param name="name">The name a report gives the handler.</param>
internal sealed class HandlerStatistics(ushort opCode, string name)
{
    // The hot counters live in one array, padded at both ends so that two handlers never share a cache line.
    private const int Padding = 8;
    private const int TotalTicksSlot = Padding;
    private const int MaxTicksSlot = Padding + 1;
    private const int FirstBucketSlot = 2 * Padding;

    private readonly long[] _data = new long[FirstBucketSlot + LatencyHistogram.BucketCount + Padding];

    private long _errors;
    private long _timeouts;
    private long _denials;

    /// <summary>Gets the opcode of the handler.</summary>
    public ushort OpCode { get; } = opCode;

    /// <summary>Gets the name a report gives the handler.</summary>
    public string Name { get; } = name;

    /// <summary>Gets the summed execution time in ticks.</summary>
    public long TotalTicks => Volatile.Read(ref _data[TotalTicksSlot]);

    /// <summary>Gets the longest execution time in ticks.</summary>
    public long MaxTicks => Volatile.Read(ref _data[MaxTicksSlot]);

    /// <summary>Gets the number of failures of the handler.</summary>
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>Gets the number of executions ended by a timeout.</summary>
    public long Timeouts => Interlocked.Read(ref _timeouts);

    /// <summary>Gets the number of packets refused by the handler's policy.</summary>
    public long Denials => Interlocked.Read(ref _denials);

    /// <summary>Gets the number of recorded executions.</summary>
    public long Executions
    {
        get
        {
            long total = 0;
            for (int i = 0; i < LatencyHistogram.BucketCount; i++)
            {
                total += Volatile.Read(ref _data[FirstBucketSlot + i]);
            }

            return total;
        }
    }

    /// <summary>Records one execution.</summary>
    /// <remarks>
    /// Writes the maximum, then the bucket, then the time; readers read the time, then the buckets, then the maximum.
    /// So a report taken meanwhile never has time of an execution it has not counted, or a counted execution longer
    /// than the maximum: the average and the percentiles stay at or below the maximum.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Record(long ticks)
    {
        ref long maxSlot = ref _data[MaxTicksSlot];
        long max = Volatile.Read(ref maxSlot);
        while (ticks > max)
        {
            long previous = Interlocked.CompareExchange(ref maxSlot, ticks, max);
            if (previous == max)
            {
                break;
            }

            max = previous;
        }

        _ = Interlocked.Increment(ref _data[FirstBucketSlot + LatencyHistogram.IndexOf(ticks)]);
        _ = Interlocked.Add(ref _data[TotalTicksSlot], ticks);
    }

    /// <summary>Records a failure of the handler.</summary>
    public void RecordError() => Interlocked.Increment(ref _errors);

    /// <summary>Records an execution ended by a timeout.</summary>
    public void RecordTimeout() => Interlocked.Increment(ref _timeouts);

    /// <summary>Records a packet refused by the handler's policy.</summary>
    public void RecordDenial() => Interlocked.Increment(ref _denials);

    /// <summary>Copies the bucket counts and returns their sum.</summary>
    public long CopyCounts(Span<long> destination)
    {
        long total = 0;
        for (int i = 0; i < LatencyHistogram.BucketCount; i++)
        {
            long count = Volatile.Read(ref _data[FirstBucketSlot + i]);
            destination[i] = count;
            total += count;
        }

        return total;
    }
}
