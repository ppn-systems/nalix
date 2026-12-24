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
        /// <summary>The pool that counts this type's gets and returns.</summary>
        private readonly TypePool _pool;

        // The pool's counts at the last ResetMetrics: the figures are measured from them. Replaced as a whole.
        private System.Runtime.CompilerServices.StrongBox<PoolCounts> _resetAt = new();

        // Misses still to be looked at one by one, after the type was first used or its figures were reset.
        private int _earlyLooks;

        public PoolMetrics(TypePool pool)
        {
            _pool = pool;
            this.RefillEarlyLooks();
        }

        /// <summary>Gets whether the peak is to be sampled at a miss.</summary>
        /// <param name="miss">The misses counted on this processor, this one included.</param>
        public bool SamplesPeakAt(long miss)
        {
            // Written only while some are left, so a busy type's misses only read it.
            if (System.Threading.Volatile.Read(ref _earlyLooks) > 0)
            {
                _ = System.Threading.Interlocked.Decrement(ref _earlyLooks);
                return true;
            }

            return (miss & (PeakSampleInterval - 1)) == 0;
        }

        // For every processor, so a burst spread over several of them is still seen whole.
        private void RefillEarlyLooks()
            => System.Threading.Volatile.Write(ref _earlyLooks, PeakSampleInterval * _pool.ProcessorSlots);

        /// <summary>Reads the counts since the last reset; <see cref="PoolCounts.Out"/> counts from the start.</summary>
        public PoolCounts ReadCounts()
        {
            // The baseline first, so the counts read after it are never older.
            PoolCounts resetAt = System.Threading.Volatile.Read(ref _resetAt).Value;
            return _pool.ReadCounts().Since(resetAt);
        }

        /// <summary>Starts the figures again from the counts of now, and returns the objects checked out now.</summary>
        public long ResetCounts()
        {
            PoolCounts now = _pool.ReadCounts();
            _ = System.Threading.Interlocked.Exchange(ref _resetAt, new(now));
            this.RefillEarlyLooks();
            return now.Outstanding;
        }

        /// <summary>
        /// Number of objects evicted/trimmed from this pool.
        /// </summary>
        public long TrimCount;

        /// <summary>Objects removed by clearing the pool.</summary>
        public long TotalDisposed;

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
        public void ObserveActivity() => this.ObserveActivity(this.ReadCounts().Traffic);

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

        /// <summary>Gets the objects the pool let go: cleared, trimmed, or refused because it was full.</summary>
        public long DisposedOf(in PoolCounts counts)
            => System.Threading.Volatile.Read(ref this.TotalDisposed)
                + System.Threading.Volatile.Read(ref this.TrimCount)
                + counts.Dropped;

        /// <summary>
        /// The highest outstanding count seen at a miss, a trim cycle or a report: not every get is looked at, so a
        /// peak reached while all gets are hits can be higher.
        /// </summary>
        public long PeakOutstanding;

        /// <summary>Raises <see cref="PeakOutstanding"/> to the current outstanding count, and returns that count.</summary>
        public long SamplePeak()
        {
            long outstanding = this.ReadCounts().Outstanding;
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

        /// <summary>
        /// The lifetimes measured when diagnostics are on. <c>ResetMetrics</c> puts a new object here.
        /// </summary>
        public LifetimeRecorder Lifetimes = new();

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


    /// <summary>How long the measured returns of a type were out, in milliseconds.</summary>
    private sealed record LifetimeStats(double AvgMs, double P95Ms, double MaxMs);

    /// <summary>The lifetimes of one type's measured returns: only objects that had a sentinel.</summary>
    /// <remarks>
    /// The average and the p95 never exceed the maximum, because of the order: a return raises the maximum, then
    /// counts itself, then adds its ticks and its sample; a read takes the ticks first, then the count, then the
    /// samples, and the maximum last. The figures are never zeroed: a reset replaces the whole object, so a return
    /// that overlaps it lands in one object or the other.
    /// </remarks>
    private sealed class LifetimeRecorder
    {
        private long _totalTicks;
        private long _measured;
        private long _maxTicks;
        private long[]? _reservoir;
        private int _reservoirIndex;

        public void Record(long elapsedTicks, int reservoirSize)
        {
            long currentMax;
            while (elapsedTicks > (currentMax = System.Threading.Interlocked.Read(ref _maxTicks)))
            {
                if (System.Threading.Interlocked.CompareExchange(ref _maxTicks, elapsedTicks, currentMax) == currentMax)
                {
                    break;
                }
            }

            _ = System.Threading.Interlocked.Increment(ref _measured);
            _ = System.Threading.Interlocked.Add(ref _totalTicks, elapsedTicks);

            long[] reservoir = System.Threading.Volatile.Read(ref _reservoir)
                ?? System.Threading.Interlocked.CompareExchange(ref _reservoir, new long[reservoirSize], null)
                ?? _reservoir;
            int index = (int)((uint)(System.Threading.Interlocked.Increment(ref _reservoirIndex) - 1) % (uint)reservoir.Length);
            System.Threading.Volatile.Write(ref reservoir[index], elapsedTicks);
        }

        /// <summary>Gets the figures, or <see langword="null"/> when no return was measured.</summary>
        public LifetimeStats? Read()
        {
            long ticks = System.Threading.Interlocked.Read(ref _totalTicks);
            long measured = System.Threading.Interlocked.Read(ref _measured);
            if (measured == 0)
            {
                return null;
            }

            long p95 = this.ReadP95Ticks();
            long max = System.Threading.Interlocked.Read(ref _maxTicks);
            return new LifetimeStats(Milliseconds(ticks / (double)measured), Milliseconds(p95), Milliseconds(max));

            static double Milliseconds(double timestampTicks) => timestampTicks / System.Diagnostics.Stopwatch.Frequency * 1000.0;
        }

        private long ReadP95Ticks()
        {
            long[]? reservoir = System.Threading.Volatile.Read(ref _reservoir);
            if (reservoir == null)
            {
                return 0;
            }

            // Only the slots written so far hold samples: until the reservoir wraps, the rest are still zero and
            // would drag the percentile down. Each sample increments the index once, starting from 0.
            uint written = (uint)System.Threading.Volatile.Read(ref _reservoirIndex);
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
    }

    /// <summary>What one type, or all of them, counted: the figures <see cref="ResetStatistics"/> starts again.</summary>
    private readonly record struct PoolTotals(TypeCounts Counts, long Created, long Disposed)
    {
        public static PoolTotals Of(PoolMetrics metrics, in PoolCounts counts)
            => new(counts.Traffic, counts.Created, metrics.DisposedOf(counts));

        public PoolTotals Plus(in PoolTotals other)
            => new(this.Counts.Plus(other.Counts), this.Created + other.Created, this.Disposed + other.Disposed);

        /// <summary>These figures without those of <paramref name="baseline"/>, never below zero.</summary>
        public PoolTotals Since(in PoolTotals baseline)
            => new(
                this.Counts.Since(baseline.Counts),
                Math.Max(0, this.Created - baseline.Created),
                Math.Max(0, this.Disposed - baseline.Disposed));
    }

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
