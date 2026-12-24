// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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
/// It minimizes contention and allocations by keeping two reusable objects bound to a specific
/// connection.
/// </para>
///
/// <para>
/// <b>Design characteristics:</b>
/// <list type="bullet">
/// <item><description>Two slots, each a field; one word holds the whole state.</description></item>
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
    // The bits of _state. The two low bits tell which slots are taken; the bits above the flags count the uses of
    // the pool, so a compare-and-swap that starts from a word of an earlier use fails.
    //
    // That word is what guards the two item fields: read the word, then the field, then swap. A swap that succeeds
    // shows that nothing happened to the pool in between, so the object read belongs to this use. Destroy() sets its
    // bit before it empties the fields.
    private const int FirstSlot = 1;
    private const int SecondSlot = 2;
    private const int AllSlots = FirstSlot | SecondSlot;
    private const int FillingBit = 4;
    private const int ReadyBit = FillingBit << 1;
    private const int DestroyedBit = ReadyBit << 1;
    private const int OneUse = DestroyedBit << 1;

    /// <summary>
    /// Reference to the global pool manager used as a fallback and source of objects.
    /// </summary>
    private readonly ObjectPoolManager _globalPool;

    // The pooled items. Null until the pool is filled, and again once it is destroyed.
    private T? _first;
    private T? _second;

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
        _first = null;
        _second = null;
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
        // The usual rent: the pool is ready and nothing is taken.
        int seen = Volatile.Read(ref _state);
        if ((seen & (ReadyBit | DestroyedBit | AllSlots)) == ReadyBit)
        {
            T? item = _first;
            if (Interlocked.CompareExchange(ref _state, seen | FirstSlot, seen) == seen)
            {
                item!.OnRent();
                return item;
            }
        }

        return this.AcquireOther();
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
        // Read before the field, so the word and the slot belong to the same use of the pool.
        int seen = Volatile.Read(ref _state);
        if (ReferenceEquals(item, _first) && (seen & DestroyedBit) == 0)
        {
            item.ResetForPool();
            if (Interlocked.CompareExchange(ref _state, seen & ~FirstSlot, seen) != seen)
            {
                this.Release(item, FirstSlot, seen);
            }

            return;
        }

        this.ReturnOther(item, seen);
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
    /// Destroy waits for a fill that is under way, so a fill ends in the use of the pool it began in.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Destroy()
    {
        int seen = Volatile.Read(ref _state);
        SpinWait spin = default;
        while (true)
        {
            if ((seen & DestroyedBit) != 0)
            {
                return;
            }

            if ((seen & FillingBit) != 0)
            {
                spin.SpinOnce();
                seen = Volatile.Read(ref _state);
                continue;
            }

            int previous = Interlocked.CompareExchange(ref _state, seen | DestroyedBit, seen);
            if (previous == seen)
            {
                break;
            }

            seen = previous;
        }

        T? first = _first;
        T? second = _second;
        _first = null;
        _second = null;

        // A taken one goes to the global pool when it is returned.
        if (first is not null && (seen & FirstSlot) == 0)
        {
            _globalPool.Return(first);
        }

        if (second is not null && (seen & SecondSlot) == 0)
        {
            _globalPool.Return(second);
        }
    }

    // A second object in flight, a lost race, or a pool that is new, being filled, full or destroyed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private T? AcquireOther()
    {
        int seen = Volatile.Read(ref _state);
        if ((seen & (ReadyBit | DestroyedBit)) == 0)
        {
            seen = this.Fill();
        }

        while ((seen & (ReadyBit | DestroyedBit)) == ReadyBit && (seen & AllSlots) != AllSlots)
        {
            bool first = (seen & FirstSlot) == 0;
            T? item = first ? _first : _second;
            int previous = Interlocked.CompareExchange(ref _state, seen | (first ? FirstSlot : SecondSlot), seen);
            if (previous == seen)
            {
                item!.OnRent();
                return item;
            }

            seen = previous;
        }

        return null;
    }

    // Not the first object, or the pool is destroyed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReturnOther(T item, int seen)
    {
        if (ReferenceEquals(item, _second) && (seen & DestroyedBit) == 0)
        {
            item.ResetForPool();
            this.Release(item, SecondSlot, seen);
            return;
        }

        // Pool destroyed or foreign object. The global pool resets what it takes back.
        _globalPool.Return(item);
    }

    // Frees the slot of an object that was just reset, unless the pool was destroyed or used again meanwhile.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Release(T item, int slot, int seen)
    {
        while (true)
        {
            int previous = Interlocked.CompareExchange(ref _state, seen & ~slot, seen);
            if (previous == seen)
            {
                return;
            }

            // Only the other slot may have changed: not the use, and the pool is not destroyed.
            if (((previous ^ seen) & ~AllSlots) != 0)
            {
                break;
            }

            seen = previous;
        }

        _globalPool.Return(item);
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

        T? first = null;
        T second;
        try
        {
            first = _globalPool.Get<T>();
            second = _globalPool.Get<T>();
        }
        catch
        {
            if (first is not null)
            {
                _globalPool.Return(first);
            }

            Volatile.Write(ref _state, unused);
            throw;
        }

        // Only this thread writes the word while it says filling.
        _first = first;
        _second = second;
        Volatile.Write(ref _state, unused | ReadyBit);
        return unused | ReadyBit;
    }
}
