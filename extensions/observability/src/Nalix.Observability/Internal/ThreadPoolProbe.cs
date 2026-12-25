// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal;

/// <summary>
/// Measures how long a queued work item waits for a thread pool thread. There is no timer: each report queues the
/// probe unless it is still waiting, and the probe is its own work item, so nothing is allocated.
/// </summary>
internal sealed class ThreadPoolProbe : IThreadPoolWorkItem
{
    private const long None = -1;

    private readonly TimeProvider _clock;
    private readonly Action<IThreadPoolWorkItem> _queue;
    private long _queuedAt = None;
    private long _lastDelayMs = None;

    public ThreadPoolProbe(TimeProvider clock, Action<IThreadPoolWorkItem> queue)
    {
        _clock = clock;
        _queue = queue;
    }

    /// <summary>A probe of the runtime's thread pool, waiting in its global queue like newly arrived work.</summary>
    public static ThreadPoolProbe OfTheThreadPool()
        => new(TimeProvider.System, static item => ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false));

    /// <summary>
    /// Returns the last measured delay, or the age of a probe still waiting if that is longer
    /// (<see langword="null"/> when there is neither), and queues a probe unless one is waiting.
    /// </summary>
    public long? Sample()
    {
        long now = _clock.GetTimestamp();
        long queuedAt = Interlocked.CompareExchange(ref _queuedAt, now, None);
        long delay = Volatile.Read(ref _lastDelayMs);
        if (queuedAt == None)
        {
            _queue(this);
        }
        else
        {
            delay = Math.Max(delay, Math.Max(0, this.SINCE(queuedAt, now)));
        }

        return delay == None ? null : delay;
    }

    /// <inheritdoc/>
    public void Execute()
    {
        Volatile.Write(ref _lastDelayMs, this.SINCE(Volatile.Read(ref _queuedAt), _clock.GetTimestamp()));
        Volatile.Write(ref _queuedAt, None);
    }

    private long SINCE(long from, long to) => (long)_clock.GetElapsedTime(from, to).TotalMilliseconds;
}
