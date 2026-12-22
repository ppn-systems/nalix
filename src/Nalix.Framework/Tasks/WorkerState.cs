// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Identity;

namespace Nalix.Framework.Tasks;

/// <summary>
/// The lifecycle state of one scheduled worker, exposed to callers as its <see cref="IWorkerHandle"/>.
/// </summary>
[DebuggerDisplay("Worker {Name} (Running={IsRunning}, Runs={TotalRuns})")]
internal sealed class WorkerState(
    ISnowflake id,
    string name,
    string group,
    IWorkerOptions opt,
    CancellationTokenSource cts,
    Func<IWorkerContext, CancellationToken, ValueTask> work) : IWorkerHandle
{
    #region Backing fields (thread-safe)

    // Monotonic progress counter updated by the worker body and reported through IWorkerHandle.
    private long _progress;

    /// <summary>
    /// Stores whether the worker is currently executing.
    /// <para>0 means idle, 1 means running.</para>
    /// </summary>
    private int _isRunning;

    /// <summary>
    /// Total number of completed attempts, including success, cancellation, and failure.
    /// </summary>
    private long _totalRuns;

    /// <summary>
    /// Start timestamp for the most recent execution, stored as UTC ticks.
    /// </summary>
    private long _startedUtcTicks;

    /// <summary>
    /// Last heartbeat timestamp for the current or most recent execution.
    /// <para>0 means there is no heartbeat yet.</para>
    /// </summary>
    private long _lastHeartbeatUtcTicks;

    /// <summary>
    /// Completion timestamp for cleanup retention.
    /// <para>0 means the worker has not completed yet.</para>
    /// </summary>
    private long _completedUtcTicks;

    /// <summary>
    /// Timestamp of when the worker was scheduled (added to queue).
    /// </summary>
    private long _scheduledUtcTicks;

    #endregion Backing fields (thread-safe)

    #region Properties

    /// <summary>
    /// Completes with <see cref="Task"/> once it is assigned, or with a completed task when the worker never starts.
    /// </summary>
    private readonly TaskCompletionSource<Task> _taskAssigned = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Holds the actual scheduled task so the manager can observe or clean it up.
    /// </summary>
    public Task? Task
    {
        get => Volatile.Read(ref field);
        set
        {
            Volatile.Write(ref field, value);
            if (value is not null)
            {
                _ = _taskAssigned.TrySetResult(value);
            }
        }
    }

    /// <summary>
    /// Gets a task that completes when the worker finishes, including while it is still queued.
    /// </summary>
    internal Task Completion => _taskAssigned.Task.Unwrap();

    public ISnowflake Id { get; } = id;

    public string Name { get; } = name;

    public string Group { get; } = group;

    public IWorkerOptions Options { get; } = opt;

    public CancellationTokenSource Cts { get; } = cts;

    public Func<IWorkerContext, CancellationToken, ValueTask> Work { get; } = work;

    public string? LastNote
    {
        get => Volatile.Read(ref field);
        private set => Volatile.Write(ref field, value);
    }

    public bool IsRunning
    {
        get => Volatile.Read(ref _isRunning) != 0;
        private set => Volatile.Write(ref _isRunning, value ? 1 : 0);
    }

    public long TotalRuns
    {
        get => Interlocked.Read(ref _totalRuns);
        private set => Interlocked.Exchange(ref _totalRuns, value);
    }

    public DateTimeOffset StartedUtc
        => new(Interlocked.Read(ref _startedUtcTicks), TimeSpan.Zero);

    public DateTimeOffset? LastHeartbeatUtc
    {
        get
        {
            long t = Interlocked.Read(ref _lastHeartbeatUtcTicks);
            return t == 0 ? null : new System.DateTimeOffset(t, System.TimeSpan.Zero);
        }
        private set
        {
            long t = value?.UtcDateTime.Ticks ?? 0L;
            _ = Interlocked.Exchange(ref _lastHeartbeatUtcTicks, t);
        }
    }

    /// <summary>
    /// Gets the completion time used by retention and cleanup logic.
    /// </summary>
    internal DateTimeOffset? CompletedUtc
    {
        get
        {
            long t = Interlocked.Read(ref _completedUtcTicks);
            return t == 0 ? null : new System.DateTimeOffset(t, System.TimeSpan.Zero);
        }
        private set
        {
            long t = value?.UtcDateTime.Ticks ?? 0L;
            _ = Interlocked.Exchange(ref _completedUtcTicks, t);
        }
    }

    internal bool HasCompleted => Interlocked.Read(ref _completedUtcTicks) != 0;

    /// <summary>
    /// Gets or sets a value indicating whether the worker runs outside the global concurrency gate.
    /// Only the manager's own long-lived monitor sets this, so it never holds a user worker slot.
    /// </summary>
    internal bool BypassesGlobalGate { get; init; }

    /// <summary>
    /// Gets or sets the registration that takes the worker out of the pending queue when it is cancelled there.
    /// Read and written under the manager's pending-workers lock.
    /// </summary>
    internal CancellationTokenRegistration QueuedCancellation { get; set; }

    /// <summary>
    /// Gets the time when the worker was scheduled.
    /// </summary>
    internal DateTimeOffset ScheduledUtc
        => new(Interlocked.Read(ref _scheduledUtcTicks), TimeSpan.Zero);

    #endregion Properties

    #region Computed Methods

    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkScheduled()
    {
        long nowTicks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        _ = Interlocked.Exchange(ref _scheduledUtcTicks, nowTicks);
    }

    /// <summary>
    /// Marks the worker as running and resets completion metadata for a new execution.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkStart()
    {
        // Capture one UTC timestamp and reuse it for all start-related fields so the
        // execution snapshot stays internally consistent.
        long nowTicks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        _ = Interlocked.Exchange(ref _startedUtcTicks, nowTicks);
        _ = Interlocked.Exchange(ref _lastHeartbeatUtcTicks, nowTicks);
        _ = Interlocked.Exchange(ref _completedUtcTicks, 0);
        this.IsRunning = true;
    }

    /// <summary>
    /// Marks the worker as finished after a successful execution.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkStop()
    {
        // Stop first so observers stop counting this worker as active before the
        // completion timestamp is published.
        this.IsRunning = false;
        _ = Interlocked.Increment(ref _totalRuns);
        long nowTicks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        _ = Interlocked.Exchange(ref _completedUtcTicks, nowTicks);
        _ = Interlocked.Exchange(ref _lastHeartbeatUtcTicks, nowTicks);
    }

    /// <summary>
    /// Marks the worker as finished after an error path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkError(Exception __)
    {
        // Error completion uses the same lifecycle fields as success so cleanup
        // and reporting do not need a separate branch.
        this.IsRunning = false;
        long ticks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;

        _ = Interlocked.Increment(ref _totalRuns);
        _ = Interlocked.Exchange(ref _completedUtcTicks, ticks);
        _ = Interlocked.Exchange(ref _lastHeartbeatUtcTicks, ticks);
    }

    /// <summary>
    /// Marks a worker that was cancelled before it ever ran as finished, without counting a run,
    /// so retention and cleanup can release it like any other completed worker.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void MarkCancelledBeforeStart()
    {
        this.IsRunning = false;
        long ticks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        _ = Interlocked.Exchange(ref _completedUtcTicks, ticks);
        _ = Interlocked.Exchange(ref _lastHeartbeatUtcTicks, ticks);
    }

    /// <summary>
    /// Completes <see cref="Completion"/> for a worker that will never start, so group waits do not hang.
    /// </summary>
    public void MarkNeverStarted() => _ = _taskAssigned.TrySetResult(System.Threading.Tasks.Task.CompletedTask);

    /// <summary>
    /// Refreshes the heartbeat timestamp to show that the worker is still alive.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Beat()
    {
        long ticks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        _ = Interlocked.Exchange(ref _lastHeartbeatUtcTicks, ticks);
    }

    /// <summary>
    /// Gets the total amount of progress accumulated by the worker.
    /// </summary>
    public long Progress => Interlocked.Read(ref _progress);

    /// <summary>
    /// Adds progress and optionally stores a human-readable note for diagnostics.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Add(long delta, string? note)
    {
        if (delta != 0)
        {
            _ = Interlocked.Add(ref _progress, delta);
        }

        if (note is not null)
        {
            this.LastNote = note;
        }

        long nowTicks = DateTimeOffset.UtcNow.UtcDateTime.Ticks;
        _ = Interlocked.Exchange(ref _lastHeartbeatUtcTicks, nowTicks);
    }

    /// <summary>
    /// Requests cancellation of the worker token source.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Cancel()
    {
        try
        {
            this.Cts?.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void IDisposable.Dispose() => this.Cancel();

    #endregion Computed Methods

    #region IWorkerHandle

    ISnowflake IWorkerHandle.Id => this.Id;

    string IWorkerHandle.Name => this.Name;

    string IWorkerHandle.Group => this.Group;

    bool IWorkerHandle.IsRunning => this.IsRunning;

    long IWorkerHandle.TotalRuns => this.TotalRuns;

    DateTimeOffset IWorkerHandle.StartedUtc => this.StartedUtc;

    [MaybeNull]
    DateTimeOffset? IWorkerHandle.LastHeartbeatUtc => this.LastHeartbeatUtc;

    long IWorkerHandle.Progress => this.Progress;

    [MaybeNull]
    string? IWorkerHandle.LastNote => this.LastNote;

    IWorkerOptions IWorkerHandle.Options => this.Options;

    #endregion IWorkerHandle
}
