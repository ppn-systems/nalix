// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;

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

        /// <summary>No health check has judged this pool yet.</summary>
        public const int NotJudged = 0;

        /// <summary>The last judged window passed or failed.</summary>
        public const int Judged = 1;

        /// <summary>The last judged window had too many misses, excused because the pool was below its capacity.</summary>
        public const int Excused = 2;

        /// <summary>What the last health check that had enough gets to judge this pool did.</summary>
        public int LastJudgement;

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

    /// <summary>The counts of one type, or their sum over the types.</summary>
    private readonly record struct TypeCounts(long Returns, long Hits, long Misses)
    {
        /// <summary>Every get is a hit or a miss.</summary>
        public long Gets => this.Hits + this.Misses;
    }

    /// <summary>The sums over the types that <see cref="ResetStatistics"/> starts again from zero.</summary>
    private readonly record struct Totals(TypeCounts Counts, long Created, long Disposed);

    /// <summary>A power of two of at least the processor count, capped at 64.</summary>
    private static int StatSlotCount()
        => (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(System.Environment.ProcessorCount, 1, 64));

    /// <summary>The percentage <paramref name="part"/> is of <paramref name="whole"/>, 0 when that is empty.</summary>
    private static double Percentage(long part, long whole) => whole > 0 ? part / (double)whole * 100.0 : 0.0;

    // The dictionary is enumerated itself: its Values property takes all of its locks and copies the list.
    private Totals SumOverTypes()
    {
        long returns = 0, hits = 0, misses = 0, created = 0, disposed = 0;
        foreach (System.Collections.Generic.KeyValuePair<Type, PoolMetrics> kvp in _metricsDict)
        {
            PoolMetrics metrics = kvp.Value;
            TypeCounts counts = metrics.ReadCounts();
            returns += counts.Returns;
            hits += counts.Hits;
            misses += counts.Misses;
            created += counts.Misses + System.Threading.Interlocked.Read(ref metrics.Preallocated);
            disposed += DisposedOf(metrics);
        }

        return new Totals(new TypeCounts(returns, hits, misses), created, disposed);
    }

    // Every object a pool let go: cleared, trimmed, or refused because the pool was full.
    private static long DisposedOf(PoolMetrics metrics)
        => System.Threading.Interlocked.Read(ref metrics.TotalDisposed)
            + System.Threading.Interlocked.Read(ref metrics.TrimCount)
            + System.Threading.Interlocked.Read(ref metrics.TotalDropped);

    /// <summary>The manager-wide totals since the last <see cref="ResetStatistics"/>, from the sums over the types.</summary>
    private Totals SinceReset(in Totals sums)
        => new(
            new TypeCounts(
                Math.Max(0, sums.Counts.Returns - System.Threading.Interlocked.Read(ref _returnsBaseline)),
                Math.Max(0, sums.Counts.Hits - System.Threading.Interlocked.Read(ref _hitsBaseline)),
                Math.Max(0, sums.Counts.Misses - System.Threading.Interlocked.Read(ref _missesBaseline))),
            Math.Max(0, sums.Created - System.Threading.Interlocked.Read(ref _createdBaseline)),
            Math.Max(0, sums.Disposed - System.Threading.Interlocked.Read(ref _disposedBaseline)));

    /// <summary>The manager-wide get and return counts since the last <see cref="ResetStatistics"/>.</summary>
    private TypeCounts ReadTotals() => this.SinceReset(this.SumOverTypes()).Counts;

    private void SetBaselines(in Totals sums)
    {
        _ = System.Threading.Interlocked.Exchange(ref _returnsBaseline, sums.Counts.Returns);
        _ = System.Threading.Interlocked.Exchange(ref _hitsBaseline, sums.Counts.Hits);
        _ = System.Threading.Interlocked.Exchange(ref _missesBaseline, sums.Counts.Misses);
        _ = System.Threading.Interlocked.Exchange(ref _createdBaseline, sums.Created);
        _ = System.Threading.Interlocked.Exchange(ref _disposedBaseline, sums.Disposed);
    }

    private void RestartUptime()
    {
        _startTime = DateTime.UtcNow;
        _ = System.Threading.Interlocked.Exchange(ref _uptimeStart, System.Diagnostics.Stopwatch.GetTimestamp());
    }
}
