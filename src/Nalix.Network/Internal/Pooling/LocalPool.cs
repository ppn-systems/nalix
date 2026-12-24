// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Framework.Memory.Objects;

namespace Nalix.Network.Internal.Pooling;

/// <summary>
/// Represents a small, connection-scoped object pool optimized for fast, lock-free access.
///
/// <para>
/// This pool acts as a <b>local cache layer</b> on top of a global <see cref="ObjectPoolManager"/>.
/// It minimizes contention and allocations by keeping a fixed-size array of reusable objects
/// bound to a specific connection.
/// </para>
///
/// <para>
/// <b>Design characteristics:</b>
/// <list type="bullet">
/// <item><description>Fixed-size pool (2 slots); one word holds its whole state.</description></item>
/// <item><description>Lock-free acquisition using <see cref="Interlocked"/> operations.</description></item>
/// <item><description>Safe fallback to global pool when local pool is unavailable or destroyed.</description></item>
/// <item><description>No object-level awareness of pool ownership (pool is externally managed).</description></item>
/// </list>
/// </para>
/// </summary>
/// <typeparam name="T">
/// The pooled object type. Must implement <see cref="IPoolRentable"/> and provide a parameterless constructor.
/// </typeparam>
internal struct LocalPool<T> where T : class, IPoolRentable, new()
{
    /// <summary>
    /// The fixed number of slots in the local pool.
    /// </summary>
    private const int Size = 2;

    // The bits of _state. The low Size bits tell which slots are taken; the bits above the flags count the uses of
    // the pool, so a compare-and-swap that starts from a word of an earlier use fails.
    private const int AllSlots = (1 << Size) - 1;
    private const int FillingBit = 1 << Size;
    private const int ReadyBit = FillingBit << 1;
    private const int DestroyedBit = ReadyBit << 1;
    private const int OneUse = DestroyedBit << 1;

    /// <summary>
    /// Reference to the global pool manager used as a fallback and source of objects.
    /// </summary>
    private readonly ObjectPoolManager _globalPool;

    /// <summary>
    /// Backing storage for pooled items. Null indicates the pool has not been filled
    /// or has been destroyed.
    /// </summary>
    private T[]? _items;

    /// <summary>
    /// The use of the pool, whether it is being filled, ready or destroyed, and which slots are taken.
    /// </summary>
    private int _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalPool{T}"/> struct.
    /// </summary>
    /// <param name="globalPool">The global pool manager used for fallback operations.</param>
    public LocalPool(ObjectPoolManager globalPool)
    {
        _globalPool = globalPool;
        _items = null;
        _state = 0;
    }

    /// <summary>
    /// Starts the next use of a pool that is new or destroyed. It is filled by its first <see cref="Acquire"/>.
    /// </summary>
    public void Reuse() => Volatile.Write(ref _state, (_state | (OneUse - 1)) + 1);

    /// <summary>
    /// Attempts to acquire an object from the local pool. The caller initializes it.
    /// </summary>
    /// <returns>The object, or <see langword="null"/> when all slots are taken or the pool is destroyed.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? Acquire()
    {
        int seen = Volatile.Read(ref _state);
        if ((seen & (ReadyBit | DestroyedBit)) == 0)
        {
            seen = this.Fill();
        }

        while ((seen & (ReadyBit | DestroyedBit)) == ReadyBit && (seen & AllSlots) != AllSlots)
        {
            // Read before the slot is taken: Destroy() may drop the array right after.
            T[]? items = _items;
            if (items == null)
            {
                break;
            }

            int slot = ~seen & (seen + 1); // The lowest free slot.
            int previous = Interlocked.CompareExchange(ref _state, seen | slot, seen);
            if (previous == seen)
            {
                T item = items[BitOperations.TrailingZeroCount(slot)];
                item.OnRent();
                return item;
            }

            seen = previous;
        }

        return null;
    }

    /// <summary>
    /// Returns an object back to the pool.
    /// </summary>
    /// <param name="item">The object to return.</param>
    /// <remarks>
    /// If the local pool is still active and owns the object, it will be returned to its slot.
    /// Otherwise, the object is safely returned to the global pool.
    ///
    /// This guarantees that objects are never leaked, even after pool destruction.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(T item)
    {
        // Read before the array, so the word and the slot belong to the same use of the pool.
        int seen = Volatile.Read(ref _state);
        T[]? items = _items;
        if (items != null && (seen & DestroyedBit) == 0)
        {
            for (int i = 0; i < Size; i++)
            {
                if (!ReferenceEquals(items[i], item))
                {
                    continue;
                }

                item.ResetForPool();

                while (true)
                {
                    int previous = Interlocked.CompareExchange(ref _state, seen & ~(1 << i), seen);
                    if (previous == seen)
                    {
                        return;
                    }

                    // Only the other slots may have changed: not the use, and the pool is not destroyed.
                    if (((previous ^ seen) & ~AllSlots) != 0)
                    {
                        break;
                    }

                    seen = previous;
                }

                break;
            }
        }

        // Pool destroyed or foreign object. The global pool resets what it takes back.
        _globalPool.Return(item);
    }

    /// <summary>
    /// Destroys the local pool and releases its resources.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This method is typically called when the associated connection is disposed.
    /// </para>
    ///
    /// <para>
    /// Behavior:
    /// <list type="bullet">
    /// <item><description>Idle objects are immediately returned to the global pool.</description></item>
    /// <item><description>
    /// Busy objects are not forcibly reclaimed. Instead, they will automatically
    /// fall back to the global pool when <see cref="Return(T)"/> is called.
    /// </description></item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// After destruction, the local pool becomes inactive: <see cref="Acquire"/> returns nothing.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Destroy()
    {
        int seen = Volatile.Read(ref _state);
        while (true)
        {
            if ((seen & DestroyedBit) != 0)
            {
                return;
            }

            int previous = Interlocked.CompareExchange(ref _state, seen | DestroyedBit, seen);
            if (previous == seen)
            {
                break;
            }

            seen = previous;
        }

        T[]? items = Interlocked.Exchange(ref _items, null);
        if (items != null)
        {
            this.GiveBack(items, taken: seen);
        }

        // The slot array is intentionally NOT returned to ArrayPool: an Acquire() that read it just before
        // Destroy() may still read items[i], and a recycled array would be cleared or refilled by another
        // connection's pool.
    }

    /// <summary>
    /// Fills the slots, once per use. A caller that loses the race waits for the one that fills.
    /// </summary>
    /// <returns>The state afterwards.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Fill()
    {
        int unused = Volatile.Read(ref _state) & ~(OneUse - 1);
        int filling = unused | FillingBit;
        int seen = Interlocked.CompareExchange(ref _state, filling, unused);
        if (seen != unused)
        {
            SpinWait spin = default;
            while (seen == filling)
            {
                spin.SpinOnce();
                seen = Volatile.Read(ref _state);
            }
            return seen;
        }

        T[] items = new T[Size];
        try
        {
            for (int i = 0; i < Size; i++)
            {
                items[i] = _globalPool.Get<T>();
            }
        }
        catch
        {
            this.GiveBack(items, taken: 0);
            _ = Interlocked.CompareExchange(ref _state, unused, filling);
            throw;
        }

        _items = items;
        seen = Interlocked.CompareExchange(ref _state, unused | ReadyBit, filling);
        if (seen == filling)
        {
            return unused | ReadyBit;
        }

        // Destroyed while the slots were filled: whoever takes the array, here or in Destroy(), gives it back. Only
        // this array is taken, not one of a later use.
        if (Interlocked.CompareExchange(ref _items, null, items) == items)
        {
            this.GiveBack(items, taken: 0);
        }

        return seen;
    }

    // Hands every filled slot that is not taken to the global pool.
    private readonly void GiveBack(T[] items, int taken)
    {
        for (int i = 0; i < Size; i++)
        {
            if (items[i] != null && (taken & (1 << i)) == 0)
            {
                _globalPool.Return(items[i]);
            }
        }
    }
}
