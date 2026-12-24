// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Framework.Memory.Internal.PoolTypes;

namespace Nalix.Framework.Memory.Objects;

public sealed partial class ObjectPoolManager
{
    #region Nested Types

    /// <summary>
    /// Detailed metrics for tracking pool performance and health.
    /// </summary>
    private sealed class PoolMetrics
    {
        /// <summary>
        /// Returns, hits and misses of this type, one padded slot per processor (the type is shared by every
        /// thread renting it, so a single counter made them all write one cache line). Summed when read.
        /// </summary>
        private readonly StatSlot[] _stats = new StatSlot[StatSlotCount() + 1];

        /// <summary>Gets the number of gets: every get is a hit or a miss, so it is not counted on its own.</summary>
        public long TotalGets => this.ReadCounts().Gets;

        /// <summary>
        /// Got from pool successfully
        /// </summary>
        public long CacheHits => this.ReadCounts().Hits;

        /// <summary>
        /// Reads each processor's slot once, its three counts together: they share a cache line, which the core
        /// writing them has to fetch back after every read.
        /// </summary>
        public TypeCounts ReadCounts()
        {
            long returns = 0, hits = 0, misses = 0;
            for (int i = 0; i < _stats.Length; i++)
            {
                returns += System.Threading.Volatile.Read(ref _stats[i].Returns);
                hits += System.Threading.Volatile.Read(ref _stats[i].Hits);
                misses += System.Threading.Volatile.Read(ref _stats[i].Misses);
            }

            return new TypeCounts(returns, hits, misses);
        }

        /// <summary>
        /// Gets the counters of the current processor. Slot 0 is never used: it shares a cache line with the array's
        /// length, which every core reads for the bounds check.
        /// </summary>
        public ref StatSlot Current => ref _stats[(System.Threading.Thread.GetCurrentProcessorId() & (_stats.Length - 2)) + 1];

        public void ResetCounts()
        {
            for (int i = 0; i < _stats.Length; i++)
            {
                _ = System.Threading.Interlocked.Exchange(ref _stats[i].Returns, 0);
                _ = System.Threading.Interlocked.Exchange(ref _stats[i].Hits, 0);
                _ = System.Threading.Interlocked.Exchange(ref _stats[i].Misses, 0);
            }
        }

        /// <summary>
        /// Number of objects evicted/trimmed from this pool.
        /// </summary>
        public long TrimCount;

        /// <summary>Objects created by preallocation; every other created object is a miss.</summary>
        public long Preallocated;

        /// <summary>Objects removed by clearing the pool.</summary>
        public long TotalDisposed;
        public long TotalDropped;
        /// <summary>The recent peak of outstanding objects the trim floor protects (see UPDATE_TRIM_PEAK).</summary>
        public long TrimPeak;

        /// <summary>The lifetime peak seen by the previous trim cycle.</summary>
        public long LastTrimLifetimePeak;

        /// <summary>
        /// <see cref="System.Environment.TickCount64"/> when activity (a Get or a Return) was last observed, 0 before
        /// the first. It is not written by Get or Return: every thread using the type would write this cache line.
        /// <see cref="ObserveActivity()"/> sets it when the counts moved since the previous observation (trim cycles
        /// and reads of the metrics), so its resolution is the interval between those.
        /// </summary>
        public long LastAccessTick;
        public string? LastAccessType;

        private long _observedGets;
        private long _observedReturns;

        /// <summary>Gets the time activity was last observed, or <see cref="DateTime.MinValue"/> before the first.</summary>
        public DateTime LastAccessUtc
        {
            get
            {
                long tick = System.Threading.Volatile.Read(ref this.LastAccessTick);
                return tick == 0 ? DateTime.MinValue : DateTime.UtcNow.AddMilliseconds(tick - System.Environment.TickCount64);
            }
        }

        /// <summary>Records the current time as the last access when the counts moved since the previous call.</summary>
        public void ObserveActivity() => this.ObserveActivity(this.ReadCounts());

        /// <summary>The same, with counts the caller has already read.</summary>
        public void ObserveActivity(in TypeCounts counts)
        {
            long gets = counts.Gets;
            long returns = counts.Returns;
            long previousGets = System.Threading.Interlocked.Exchange(ref _observedGets, gets);
            long previousReturns = System.Threading.Interlocked.Exchange(ref _observedReturns, returns);

            if (gets != previousGets || returns != previousReturns)
            {
                this.LastAccessType = returns != previousReturns ? "Return" : "Get";
                System.Threading.Volatile.Write(ref this.LastAccessTick, System.Environment.TickCount64);
            }
        }

        public int ConsecutiveFailures;

        private int _lastVerdict;

        /// <summary>Gets the pool's health as the checks left it.</summary>
        public PoolHealth Health => new(
            System.Threading.Volatile.Read(ref this.ConsecutiveFailures),
            (PoolVerdict)System.Threading.Volatile.Read(ref _lastVerdict));

        /// <summary>Takes in a health check's verdict and returns the failures now in a row.</summary>
        public int Record(PoolVerdict verdict)
        {
            _ = System.Threading.Interlocked.Exchange(ref _lastVerdict, (int)verdict);
            if (verdict == PoolVerdict.Failed)
            {
                return System.Threading.Interlocked.Increment(ref this.ConsecutiveFailures);
            }

            _ = System.Threading.Interlocked.Exchange(ref this.ConsecutiveFailures, 0);
            return 0;
        }

        public void ResetHealth()
        {
            _ = System.Threading.Interlocked.Exchange(ref _lastVerdict, (int)PoolVerdict.NotJudged);
            _ = System.Threading.Interlocked.Exchange(ref this.ConsecutiveFailures, 0);
        }

        /// <summary>Gets the objects created: every miss, plus the preallocated ones.</summary>
        public long CreatedOf(in TypeCounts counts) => counts.Misses + System.Threading.Interlocked.Read(ref this.Preallocated);

        /// <summary>Gets the objects the pool let go: cleared, trimmed, or refused because it was full.</summary>
        public long Disposed
            => System.Threading.Interlocked.Read(ref this.TotalDisposed)
                + System.Threading.Interlocked.Read(ref this.TrimCount)
                + System.Threading.Interlocked.Read(ref this.TotalDropped);

        /// <summary>
        /// Gets the number of objects currently checked out (Get without Return): the gets minus the returns, both
        /// summed from the per-processor counts, so nothing on the Get or Return path writes a shared counter.
        /// </summary>
        public long Outstanding => this.OutstandingOf(this.ReadCounts());

        /// <summary><see cref="Outstanding"/> from counts the caller has already read.</summary>
        public long OutstandingOf(in TypeCounts counts)
            => System.Math.Max(0, System.Threading.Interlocked.Read(ref this.OutstandingAtReset) + counts.Gets - counts.Returns);

        /// <summary>
        /// Objects still checked out when the per-type counts were last reset (see <c>ResetMetrics</c>). The gets and
        /// returns start again from zero, but those objects are still out and their returns are counted later.
        /// </summary>
        public long OutstandingAtReset;

        /// <summary>
        /// The highest outstanding count seen at a miss, a trim cycle or a report: not every get is looked at, so a
        /// peak reached while all gets are hits can be higher.
        /// </summary>
        public long PeakOutstanding;

        /// <summary>Raises <see cref="PeakOutstanding"/> to the current outstanding count, and returns that count.</summary>
        public long SamplePeak()
        {
            long outstanding = this.Outstanding;
            this.RaisePeak(outstanding);
            return outstanding;
        }

        /// <summary>Raises <see cref="PeakOutstanding"/> to <paramref name="outstanding"/> when that is higher.</summary>
        public void RaisePeak(long outstanding)
        {
            long peak;
            while (outstanding > (peak = System.Threading.Interlocked.Read(ref this.PeakOutstanding)))
            {
                if (System.Threading.Interlocked.CompareExchange(ref this.PeakOutstanding, outstanding, peak) == peak)
                {
                    break;
                }
            }
        }

        /// <summary>Forgets the observed counts after the per-processor counts were reset.</summary>
        public void ResetObservation()
        {
            _ = System.Threading.Interlocked.Exchange(ref _observedGets, 0);
            _ = System.Threading.Interlocked.Exchange(ref _observedReturns, 0);
        }

        // Diagnostic Metrics (Only populated when diagnostics enabled)
        public long TotalLifetimeTicks;

        /// <summary>The returns <see cref="TotalLifetimeTicks"/> covers: only objects that had a sentinel.</summary>
        public long MeasuredReturns;

        /// <summary>
        /// Gets the lifetimes of the measured returns, or <see langword="null"/> when none was measured.
        /// </summary>
        /// <remarks>
        /// The average and the p95 never exceed the maximum, because of the order: a return raises the maximum, then
        /// counts itself, then adds its ticks and its sample (see <c>ReturnCore</c>); here the ticks are read first,
        /// then the count, then the samples, and the maximum last.
        /// </remarks>
        public LifetimeStats? ReadLifetime()
        {
            long ticks = System.Threading.Interlocked.Read(ref this.TotalLifetimeTicks);
            long measured = System.Threading.Interlocked.Read(ref this.MeasuredReturns);
            if (measured == 0)
            {
                return null;
            }

            long p95 = this.ReadP95Ticks();
            long max = System.Threading.Interlocked.Read(ref this.MaxLifetimeTicks);
            return new LifetimeStats(Milliseconds(ticks / (double)measured), Milliseconds(p95), Milliseconds(max));

            static double Milliseconds(double timestampTicks) => timestampTicks / System.Diagnostics.Stopwatch.Frequency * 1000.0;
        }

        private long ReadP95Ticks()
        {
            long[]? reservoir = this.LifetimeReservoir;
            if (reservoir == null)
            {
                return 0;
            }

            // Only the slots written so far hold samples: until the reservoir wraps, the rest are still zero and
            // would drag the percentile down. Each sample increments ReservoirIndex once, starting from 0.
            uint written = (uint)System.Threading.Volatile.Read(ref this.ReservoirIndex);
            int count = written >= (uint)reservoir.Length ? reservoir.Length : (int)written;
            if (count == 0)
            {
                return 0;
            }

            // Copy and sort for percentile calculation (diagnostic only, so allocation is OK)
            long[] samples = new long[count];
            System.Array.Copy(reservoir, samples, count);
            System.Array.Sort(samples);

            // Find the 95th percentile
            int index = (int)(samples.Length * 0.95);
            return samples[index];
        }

        public long MaxLifetimeTicks;
        public long[]? LifetimeReservoir;
        public int ReservoirIndex;

        public long LastHealthGets;
        public long LastHealthHits;
        public long LastHealthMisses;
        public long LastHealthPeakOutstanding;
        public long LastPoolFailureLogUtcTicks;
        public int LastPoolFailureSeverity;

        public long LastTrimGets;
        public long LastTrimHits;
    }

    #endregion Nested Types


    /// <summary>
    /// The counters of one processor. 128 bytes apart from the next slot's: an array's elements start 16 bytes into the
    /// object, which is not cache-line aligned, so 64-byte slots straddled two lines and each line was shared by two
    /// processors' slots.
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 128)]
    private struct StatSlot
    {
        [System.Runtime.InteropServices.FieldOffset(0)]
        public long Returns;

        [System.Runtime.InteropServices.FieldOffset(8)]
        public long Hits;

        [System.Runtime.InteropServices.FieldOffset(16)]
        public long Misses;
    }

    /// <summary>How long the measured returns of a type were out, in milliseconds.</summary>
    private readonly record struct LifetimeStats(double AvgMs, double P95Ms, double MaxMs);

    /// <summary>The counts of one type, or their sum over the types.</summary>
    private readonly record struct TypeCounts(long Returns, long Hits, long Misses)
    {
        /// <summary>Every get is a hit or a miss.</summary>
        public long Gets => this.Hits + this.Misses;

        /// <summary>The percentage of the gets that were hits.</summary>
        public double HitRate => this.PercentageOfGets(this.Hits);

        /// <summary>The percentage of the gets that were misses.</summary>
        public double MissRate => this.PercentageOfGets(this.Misses);

        private double PercentageOfGets(long part) => this.Gets > 0 ? part / (double)this.Gets * 100.0 : 0.0;
    }

    /// <summary>What one type, or all of them, counted: the figures <see cref="ResetStatistics"/> starts again.</summary>
    private readonly record struct PoolTotals(TypeCounts Counts, long Created, long Disposed)
    {
        public static PoolTotals Of(PoolMetrics metrics, in TypeCounts counts)
            => new(counts, metrics.CreatedOf(counts), metrics.Disposed);

        public PoolTotals Plus(in PoolTotals other)
            => new(
                new TypeCounts(
                    this.Counts.Returns + other.Counts.Returns,
                    this.Counts.Hits + other.Counts.Hits,
                    this.Counts.Misses + other.Counts.Misses),
                this.Created + other.Created,
                this.Disposed + other.Disposed);

        /// <summary>These figures without those of <paramref name="baseline"/>, never below zero.</summary>
        public PoolTotals Since(in PoolTotals baseline)
            => new(
                new TypeCounts(
                    Math.Max(0, this.Counts.Returns - baseline.Counts.Returns),
                    Math.Max(0, this.Counts.Hits - baseline.Counts.Hits),
                    Math.Max(0, this.Counts.Misses - baseline.Counts.Misses)),
                Math.Max(0, this.Created - baseline.Created),
                Math.Max(0, this.Disposed - baseline.Disposed));
    }

    /// <summary>A power of two of at least the processor count, capped at 64.</summary>
    private static int StatSlotCount()
        => (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(System.Environment.ProcessorCount, 1, 64));

    // The dictionary is enumerated itself: its Values property takes all of its locks and copies the list.
    private PoolTotals SumOverTypes()
    {
        PoolTotals sum = default;
        foreach (System.Collections.Generic.KeyValuePair<Type, PoolMetrics> kvp in _metricsDict)
        {
            sum = sum.Plus(PoolTotals.Of(kvp.Value, kvp.Value.ReadCounts()));
        }

        return sum;
    }

    /// <summary>The manager-wide totals since the last <see cref="ResetStatistics"/>, from the sums over the types.</summary>
    private PoolTotals SinceReset(in PoolTotals sums) => sums.Since(System.Threading.Volatile.Read(ref _baseline).Value);

    /// <summary>The manager-wide get and return counts since the last <see cref="ResetStatistics"/>.</summary>
    private TypeCounts ReadTotals() => this.SinceReset(this.SumOverTypes()).Counts;

    private void RestartUptime()
    {
        _startTime = DateTime.UtcNow;
        _ = System.Threading.Interlocked.Exchange(ref _uptimeStart, System.Diagnostics.Stopwatch.GetTimestamp());
    }
}
