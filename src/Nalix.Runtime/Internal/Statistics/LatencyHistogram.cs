// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>
/// Bucket layout of a log-linear latency histogram over <see cref="TimeSpan"/> ticks (100 ns): four buckets per
/// power of two from 8 ticks (0.8 µs) to 2^29 ticks (about 54 s), one bucket below and one overflow bucket.
/// A bucket is at most a quarter of its lower edge wide, so a percentile is within 25 % of the real value.
/// </summary>
internal static class LatencyHistogram
{
    private const int FirstExponent = 3;
    private const int EndExponent = 29;
    private const int SubBucketBits = 2;

    /// <summary>The number of buckets, including the one below the range and the overflow bucket.</summary>
    public const int BucketCount = ((EndExponent - FirstExponent) << SubBucketBits) + 2;

    /// <summary>Gets the bucket that counts an elapsed time.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int IndexOf(long ticks)
    {
        if (ticks < (1L << FirstExponent))
        {
            return 0;
        }

        if (ticks >= (1L << EndExponent))
        {
            return BucketCount - 1;
        }

        int exponent = BitOperations.Log2((ulong)ticks);
        int subBucket = (int)(ticks >> (exponent - SubBucketBits)) & ((1 << SubBucketBits) - 1);
        return 1 + ((exponent - FirstExponent) << SubBucketBits) + subBucket;
    }

    /// <summary>Gets the smallest elapsed time a bucket counts.</summary>
    public static long LowerBound(int index)
    {
        if (index <= 0)
        {
            return 0;
        }

        int exponent = FirstExponent + ((index - 1) >> SubBucketBits);
        long subBucket = (index - 1) & ((1 << SubBucketBits) - 1);
        return (1L << exponent) + (subBucket << (exponent - SubBucketBits));
    }

    /// <summary>
    /// Estimates a percentile (nearest rank) as the middle of the bucket that holds it.
    /// </summary>
    /// <param name="counts">One count per bucket.</param>
    /// <param name="percent">The percentile, from 1 to 100.</param>
    /// <param name="maxTicks">The largest time recorded, used to keep the estimate from passing it.</param>
    /// <returns>The estimate in ticks, or <see langword="null"/> when nothing was counted.</returns>
    public static long? Percentile(ReadOnlySpan<long> counts, int percent, long maxTicks)
    {
        long total = 0;
        foreach (long count in counts)
        {
            total += count;
        }

        if (total == 0)
        {
            return null;
        }

        long rank = ((total * percent) + 99) / 100;
        long seen = 0;
        int index = 0;
        while (index < counts.Length - 1)
        {
            seen += counts[index];
            if (seen >= rank)
            {
                break;
            }

            index++;
        }

        long lower = LowerBound(index);
        if (index == BucketCount - 1)
        {
            return lower;
        }

        long middle = (lower + LowerBound(index + 1)) / 2;
        return maxTicks >= lower ? Math.Min(middle, maxTicks) : middle;
    }
}
