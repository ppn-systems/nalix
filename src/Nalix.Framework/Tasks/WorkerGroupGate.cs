// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Framework.Tasks;

/// <summary>
/// The concurrency gate of one worker group: a semaphore whose capacity can change while its slots are held.
/// </summary>
internal sealed class WorkerGroupGate
{
    public SemaphoreSlim SemaphoreSlim { get; }
    public int Capacity { get; private set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="TaskManager.SetGroupConcurrencyLimit"/> set the capacity. That
    /// runtime limit then applies to the group's workers whatever limit their options declare.
    /// </summary>
    public bool SetAtRuntime { get; set; }

    private int _deficiency;

    public WorkerGroupGate(int capacity)
    {
        this.Capacity = Math.Max(1, capacity);
        this.SemaphoreSlim = new SemaphoreSlim(this.Capacity, int.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Adjust(int newCapacity)
    {
        newCapacity = Math.Max(1, newCapacity);
        int previous = this.Capacity;
        if (previous == newCapacity)
        {
            return;
        }

        this.Capacity = newCapacity;
        int delta = newCapacity - previous;

        if (delta > 0)
        {
            int toRelease = delta;
            int def = Volatile.Read(ref _deficiency);
            while (def > 0 && toRelease > 0)
            {
                int consumed = Math.Min(def, toRelease);
                if (Interlocked.CompareExchange(ref _deficiency, def - consumed, def) == def)
                {
                    toRelease -= consumed;
                }

                def = Volatile.Read(ref _deficiency);
            }
            if (toRelease > 0)
            {
                _ = this.SemaphoreSlim.Release(toRelease);
            }
        }
        else if (delta < 0)
        {
            int toSteal = -delta;
            for (int i = 0; i < toSteal; i++)
            {
                if (!this.SemaphoreSlim.Wait(0))
                {
                    _ = Interlocked.Increment(ref _deficiency);
                }
            }
        }
    }

    internal void Release()
    {
        int def = Volatile.Read(ref _deficiency);
        while (def > 0)
        {
            if (Interlocked.CompareExchange(ref _deficiency, def - 1, def) == def)
            {
                return;
            }

            def = Volatile.Read(ref _deficiency);
        }

        _ = this.SemaphoreSlim.Release();
    }
}
