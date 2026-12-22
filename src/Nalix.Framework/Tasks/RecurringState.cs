// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;

namespace Nalix.Framework.Tasks;

/// <summary>
/// The lifecycle state of one recurring job, exposed to callers as its <see cref="IRecurringHandle"/>.
/// </summary>
[DebuggerDisplay("Recurring {Name} (Every={Interval}, Runs={TotalRuns}, Failures={ConsecutiveFailures})")]
internal sealed class RecurringState(
    string name,
    TimeSpan iv,
    IRecurringOptions opt,
    CancellationTokenSource cts) : IRecurringHandle
{
    #region Properties / fields

    private int _isPaused;

    // Recurring jobs use a one-per-loop gate when NonReentrant is enabled so an
    // overrun does not overlap with the next scheduled tick.
#pragma warning disable CA2213 // Disposed by the owning scheduler (Cancel/CancelAll) only after the loop has observed cancellation.
    public readonly SemaphoreSlim Gate = new(1, 1);
#pragma warning restore CA2213

    // Owning scheduler, set once the state is registered; lets handle disposal unregister it.
    public RecurringJobScheduler? Owner;

    // The running task reference is tracked only for diagnostics and cleanup.
    public Task? Task;

    public string Name { get; } = name;

    public TimeSpan Interval { get; } = iv;

    public IRecurringOptions Options { get; } = opt;

    public CancellationTokenSource CancellationTokenSource { get; } = cts;

    // Precompute the interval in stopwatch ticks once so the loop does not repeat
    // the TimeSpan conversion on every iteration.
    public long IntervalTicks { get; } = (long)(iv.TotalSeconds * Stopwatch.Frequency) switch
    {
        <= 0 => 1,
        var x => x
    };

    /// <summary>
    /// Total number of times the recurring job has been attempted.
    /// </summary>
    private long _totalRuns;

    // Consecutive failure counter used to decide when exponential backoff starts.
    private int _consecutiveFailures;

    /// <summary>
    /// Stores whether the recurring job is currently executing.
    /// <para>0 means idle, 1 means running.</para>
    /// </summary>
    private int _isRunning;

    /// <summary>
    /// Timestamp of the most recent execution start in UTC ticks.
    /// </summary>
    private long _lastRunUtcTicks;

    public long TotalRuns
    {
        get => Interlocked.Read(ref _totalRuns);
        private set => Interlocked.Exchange(ref _totalRuns, value);
    }

    public int ConsecutiveFailures
    {
        get => Volatile.Read(ref _consecutiveFailures);
        private set => Volatile.Write(ref _consecutiveFailures, value);
    }

    public bool IsRunning
    {
        get => Volatile.Read(ref _isRunning) != 0;
        private set => Volatile.Write(ref _isRunning, value ? 1 : 0);
    }

    public DateTimeOffset? LastRunUtc
    {
        get
        {
            long t = Interlocked.Read(ref _lastRunUtcTicks);
            return t == 0 ? null : new System.DateTimeOffset(t, System.TimeSpan.Zero);
        }
        private set
        {
            long t = value?.UtcDateTime.Ticks ?? 0L;
            _ = Interlocked.Exchange(ref _lastRunUtcTicks, t);
        }
    }

    public bool IsPaused
    {
        get => Volatile.Read(ref _isPaused) != 0;
        private set => Volatile.Write(ref _isPaused, value ? 1 : 0);
    }

    public DateTimeOffset? NextRunUtc => this.LastRunUtc?.Add(this.Interval);

    #endregion Properties / fields

    #region Computed Methods

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Pause() => this.IsPaused = true;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Resume() => this.IsPaused = false;

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkStart()
    {
        this.IsRunning = true;
        this.LastRunUtc = DateTimeOffset.UtcNow;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkSuccess()
    {
        this.IsRunning = false;
        this.ConsecutiveFailures = 0;
        _ = Interlocked.Increment(ref _totalRuns);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkFailure()
    {
        this.IsRunning = false;
        _ = Interlocked.Increment(ref _consecutiveFailures);
        _ = Interlocked.Increment(ref _totalRuns);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkCancelled() => this.IsRunning = false;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Cancel()
    {
        try
        {
            this.CancellationTokenSource.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void IDisposable.Dispose()
    {
        // While registered, route through the owner so the entry leaves the schedule and the
        // CTS/Gate are disposed only after the loop observed cancellation.
        RecurringJobScheduler? owner = this.Owner;
        if (owner is not null && owner.IsRegistered(this))
        {
            owner.Cancel(this.Name);
        }
        else
        {
            this.Cancel();
        }

        this.IsPaused = false;
    }

    #endregion Computed Methods

    #region IRecurringHandle

    string IRecurringHandle.Name => this.Name;

    bool IRecurringHandle.IsPaused => this.IsPaused;

    bool IRecurringHandle.IsRunning => this.IsRunning;

    long IRecurringHandle.TotalRuns => this.TotalRuns;

    int IRecurringHandle.ConsecutiveFailures => this.ConsecutiveFailures;

    [MaybeNull]
    DateTimeOffset? IRecurringHandle.LastRunUtc => this.LastRunUtc;

    [MaybeNull]
    DateTimeOffset? IRecurringHandle.NextRunUtc => this.NextRunUtc;

    TimeSpan IRecurringHandle.Interval => this.Interval;

    IRecurringOptions IRecurringHandle.Options => this.Options;

    #endregion IRecurringHandle
}
