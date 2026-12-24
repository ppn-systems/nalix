// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions;

namespace Nalix.Framework.Memory.Internal.PoolTypes;

/// <summary>
/// Type-specific object pool implementation backed by a preallocated fixed-slot array.
/// <para>
/// Objects are stored in <see cref="IPoolable"/>?[] slots.
/// <see cref="TryPop"/> scans slots and uses <see cref="Interlocked.Exchange{T}(ref T, T)"/>
/// to atomically claim a non-null slot.
/// <see cref="TryPush"/> scans slots and uses <see cref="Interlocked.CompareExchange{T}(ref T, T, T)"/>
/// to atomically fill an empty slot.
/// This design allocates only once during construction and keeps hot-path operations allocation-free.
/// </para>
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="TypePool"/> class.
/// </remarks>
/// <param name="maxCapacity">The maximum capacity of this pool.</param>
[SkipLocalsInit]
[EditorBrowsable(EditorBrowsableState.Never)]
internal class TypePool(int maxCapacity)
{
    #region Fields

    private int _maxCapacity = maxCapacity;
    private int _clearGeneration;

    /// <summary>
    /// Fixed-slot array. Individual slots are atomically swapped between null and non-null.
    /// The reference only changes when <see cref="SetMaxCapacity"/> resizes the pool.
    /// </summary>
    private IPoolable?[] _slots = new IPoolable?[maxCapacity > 0 ? maxCapacity : 1];

    /// <summary>Serializes slot-array growth; hot-path readers never take this lock.</summary>
    private readonly Lock _growLock = new();

    /// <summary>
    /// The counts of this type's rents and returns, one padded slot per processor (summed when read): one shared
    /// counter made every core write the same cache line on every rent and return. They only rise, and each rent and
    /// each return raises exactly one of them; what the pool holds and what is out both follow from them.
    /// </summary>
    private readonly CountSlot[] _counts = new CountSlot[CountSlotCount() + 1];

    // What is rare: objects put in by preallocation, removed by a trim, a clear or a change of the capacity, and
    // returned ones refused because the pool was full.
    private long _added;
    private long _removed;
    private long _dropped;

    #endregion Fields

    #region Properties

    /// <summary>
    /// Gets the number of objects available in this pool.
    /// </summary>
    /// <remarks>
    /// A figure, read in one pass: what was put in before what was taken out, processor by processor, so a rent and
    /// return between two reads never looks like stock. An object that changes processors while the pass runs can
    /// still be counted twice or not at all, so the figure is bounded by the slots.
    /// </remarks>
    public int AvailableCount
    {
        get
        {
            long held = Volatile.Read(ref _added);
            held -= Volatile.Read(ref _removed);
            foreach (ref CountSlot slot in _counts.AsSpan(1))
            {
                held += ReadHeld(ref slot);
            }

            return (int)System.Math.Clamp(held, 0, _slots.Length);
        }
    }

    // Put, then taken, then put again: unchanged, the two belong to one instant. Without the second look, a reader
    // that is held up between the two reads would take every rent made meanwhile off the figure.
    private static long ReadHeld(ref CountSlot slot)
    {
        long put = Volatile.Read(ref slot.Put);
        for (int attempt = 0; ; attempt++)
        {
            long taken = Volatile.Read(ref slot.Taken);
            long again = Volatile.Read(ref slot.Put);
            if (again == put || attempt == 8)
            {
                return put - taken;
            }

            put = again;
        }
    }

    /// <summary>
    /// Gets whether the pool holds nothing, for a return that would otherwise keep its object on the thread. A wrong
    /// "yes" costs a push into the shared pool and nothing else.
    /// </summary>
    public bool LooksEmpty
    {
        get
        {
            // The first slot of this processor's run first: occupied in the usual case, and one read.
            IPoolable?[] slots = _slots;
            return (slots.Length == 0 || Volatile.Read(ref slots[RegionStart(Thread.GetCurrentProcessorId(), slots.Length)]) is null)
                && this.HeldForEmptyAndFullChecks() <= 0;
        }
    }

    /// <summary>Gets the number of processors the counts are kept apart for.</summary>
    public int ProcessorSlots => _counts.Length - 1;

    /// <summary>
    /// Incremented by every <see cref="Clear"/>. Thread-local cache slots remember the value they were
    /// filled under, so an object cached before a clear is not handed out after it.
    /// </summary>
    public int ClearGeneration => Volatile.Read(ref _clearGeneration);

    /// <summary>
    /// Gets the maximum capacity of this pool.
    /// </summary>
    public int MaxCapacity => Volatile.Read(ref _maxCapacity);

    #endregion Properties

    #region Public Methods

    /// <summary>
    /// Sets the maximum capacity of this pool.
    /// </summary>
    /// <param name="maxCapacity">The maximum capacity of this pool.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetMaxCapacity(int maxCapacity)
    {
        if (maxCapacity < 0)
        {
            return;
        }

        _ = Interlocked.Exchange(ref _maxCapacity, maxCapacity);

        if (maxCapacity == 0)
        {
            // A capacity of zero turns pooling off: an object a thread-local slot still holds was cached under the
            // old capacity, so it is dropped (as after Clear) instead of being handed out again.
            _ = Interlocked.Increment(ref _clearGeneration);
        }

        // The slot array is the capacity: growing needs a larger one, and lowering moves the pool into a smaller
        // one. A slot array larger than the capacity made every push sum the per-processor counts (reading cache
        // lines the other cores keep writing) to tell whether the pool was full.
        if (maxCapacity != _slots.Length)
        {
            this.ResizeSlots(maxCapacity);
        }
    }

    /// <summary>
    /// Moves the pooled objects into a slot array of <paramref name="maxCapacity"/> slots (at least one), removing those
    /// that do not fit. Runs only on capacity changes, normally while a host configures its pools.
    /// </summary>
    private void ResizeSlots(int maxCapacity)
    {
        lock (_growLock)
        {
            IPoolable?[] current = _slots;
            // Compare the requested size, not the one-slot minimum: lowering a one-slot pool to zero must still
            // drop the object it holds.
            if (maxCapacity == current.Length)
            {
                return;
            }

            IPoolable?[] resized = new IPoolable?[maxCapacity > 0 ? maxCapacity : 1];
            int kept = 0;
            int removed = 0;
            for (int i = 0; i < current.Length; i++)
            {
                IPoolable? obj = Interlocked.Exchange(ref current[i], null);
                if (obj is null)
                {
                    continue;
                }

                if (kept < maxCapacity)
                {
                    resized[kept++] = obj;
                }
                else
                {
                    removed++;
                }
            }

            _ = Interlocked.Exchange(ref _slots, resized);

            // A push that raced the move can have landed in a slot already passed, before it could see the new
            // array (see TryInsert): that object is removed, as a trimmed one is.
            for (int i = 0; i < current.Length; i++)
            {
                if (Interlocked.Exchange(ref current[i], null) is not null)
                {
                    removed++;
                }
            }

            _ = Interlocked.Add(ref _removed, removed);
        }
    }

    /// <summary>
    /// Tries to hand a rented object back to the pool.
    /// </summary>
    /// <param name="obj">The object to add.</param>
    /// <returns>True if the object was added and counted as returned, false if the pool is full.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPush(IPoolable obj)
    {
        int processor = Thread.GetCurrentProcessorId();
        if (!this.TryInsert(obj, processor))
        {
            return false;
        }

        _ = Interlocked.Increment(ref this.SlotOf(processor).Put);
        return true;
    }

    /// <summary>Tries to put a preallocated object, one that was never rented, into the pool.</summary>
    /// <param name="obj">The object to add.</param>
    /// <returns>True if the object was added, false if the pool is full.</returns>
    public bool TryAdd(IPoolable obj)
    {
        if (!this.TryInsert(obj, Thread.GetCurrentProcessorId()))
        {
            return false;
        }

        _ = Interlocked.Increment(ref _added);
        return true;
    }

    /// <summary>Counts a rent that had to create its object.</summary>
    /// <returns>The misses counted on this processor, this one included.</returns>
    public long CountMiss() => Interlocked.Increment(ref this.SlotOf(Thread.GetCurrentProcessorId()).Missed);

    /// <summary>Counts a rent served by a thread-local slot: the pool holds what it held.</summary>
    public void CountCachedRent() => Interlocked.Increment(ref this.SlotOf(Thread.GetCurrentProcessorId()).CacheTaken);

    /// <summary>Counts a return kept by a thread-local slot: the pool holds what it held.</summary>
    public void CountCachedReturn() => Interlocked.Increment(ref this.SlotOf(Thread.GetCurrentProcessorId()).CachePut);

    /// <summary>Counts a return the pool refused because it was full.</summary>
    public void CountDropped() => Interlocked.Increment(ref _dropped);

    /// <summary>Reads every count of this type since it was created.</summary>
    public PoolCounts ReadCounts()
    {
        long hits = 0, misses = 0, returns = 0;

        // All rents before all returns, so that what is out reads low under load and never high.
        for (int i = 1; i < _counts.Length; i++)
        {
            hits += Volatile.Read(ref _counts[i].Taken) + Volatile.Read(ref _counts[i].CacheTaken);
            misses += Volatile.Read(ref _counts[i].Missed);
        }

        for (int i = 1; i < _counts.Length; i++)
        {
            returns += Volatile.Read(ref _counts[i].Put) + Volatile.Read(ref _counts[i].CachePut);
        }

        long dropped = Volatile.Read(ref _dropped);
        returns += dropped;
        return new PoolCounts(new TypeCounts(returns, hits, misses), Volatile.Read(ref _added), dropped, hits + misses - returns);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryInsert(IPoolable obj, int processor)
    {
        while (true)
        {
            IPoolable?[] slots = _slots;
            int length = slots.Length;

            // The slot array bounds the pool: when it is full the scan finds no empty slot. Only a capacity lowered
            // below the array's length (SetMaxCapacity) needs the count, which is summed for it.
            int max = Volatile.Read(ref _maxCapacity);
            if (max < length && this.HeldForEmptyAndFullChecks() >= max)
            {
                return false;
            }

            int i = RegionStart(processor, length);
            int n = 0;
            // Read first: a CAS on an occupied slot is a locked instruction for nothing.
            while (Volatile.Read(ref slots[i]) != null || Interlocked.CompareExchange(ref slots[i], obj, null) != null)
            {
                if (++n == length)
                {
                    return false; // Every slot is occupied: the pool is full.
                }

                i = i + 1 == length ? 0 : i + 1;
            }

            // A resize may have passed this slot before the object landed in it: then take the object back and store
            // it in the new array, or it stayed counted but out of reach.
            if (Volatile.Read(ref _slots) == slots || Interlocked.CompareExchange(ref slots[i], null, obj) != obj)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Where the current processor starts scanning: its own run of eight slots (64 bytes), so threads on different
    /// cores push and pop on different cache lines instead of all fighting over the first slots. Runs start 16 slots
    /// (128 bytes) apart: the array is not cache-line aligned, so runs placed back to back shared a line with their
    /// neighbours. The first run starts 16 slots in, away from the array's length, which every access reads for its
    /// bounds check. A scan still wraps over the whole array, so capacity and what can be found are unchanged.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RegionStart(int processor, int length) => (int)((uint)((processor * RegionStride) + RegionStride) % (uint)length);

    /// <summary>
    /// Tries to get an object from the pool.
    /// </summary>
    /// <param name="obj">The object from the pool.</param>
    /// <returns>True if an object was retrieved, false if the pool is empty.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryPop(out IPoolable? obj)
    {
        IPoolable?[] slots = _slots;
        int length = slots.Length;
        int processor = Thread.GetCurrentProcessorId();
        int start = RegionStart(processor, length);
        ref CountSlot counts = ref this.SlotOf(processor);

        // This core's own run first: a busy pool almost always has an object there.
        int region = length < RegionSize ? length : RegionSize;
        if (TryTake(slots, start, region, length, out obj, out _))
        {
            // This processor's returns reach its own rents again, so it forgets the other run: looking there first
            // took the objects of a processor that was using them, and the two kept taking each other's.
            if (counts.Near != 0)
            {
                counts.Near = 0;
            }

            _ = Interlocked.Increment(ref counts.Taken);
            return true;
        }

        if (region == length || !this.TryPopElsewhere(slots, start, ref counts.Near, out obj))
        {
            return false;
        }

        _ = Interlocked.Increment(ref counts.Taken);
        return true;
    }

    /// <summary>Looks for an object outside the run that starts at <paramref name="start"/>.</summary>
    /// <param name="slots">The slot array.</param>
    /// <param name="start">Where the current processor's run starts.</param>
    /// <param name="near">
    /// Where this processor last found an object outside its run, plus one (0: nowhere since its run last had one, or
    /// since the pool was last empty).
    /// Only a place to look first: the CAS still decides, and a stale value costs one look.
    /// </param>
    /// <param name="obj">The object found.</param>
    private bool TryPopElsewhere(IPoolable?[] slots, int start, ref int near, out IPoolable? obj)
    {
        int length = slots.Length;
        int stride = length < RegionStride ? length : RegionStride;

        // A thread that rents what another returns finds it where it found the last one, without reading the counts
        // of every processor, which the others keep writing.
        int remembered = near;
        if (remembered > 0 && TryTake(slots, remembered - 1, stride, length, out obj, out int found))
        {
            return Remember(ref near, found);
        }

        // An empty pool answers from the counts. It used to scan every slot (2048 by default) first, on every
        // Get of a type that is rented and never returned, such as the responses a client hands to its caller.
        // A push counts after it lands, so a pop racing it may miss that object: it is only a miss.
        obj = null;
        if (this.HeldForEmptyAndFullChecks() <= 0)
        {
            // Nothing to remember in an empty pool, or a type that is never returned paid that look on every miss.
            // Written only when set: the other processors' misses read this line.
            if (remembered != 0)
            {
                near = 0;
            }

            return false;
        }

        // Then the other processors' runs and the eight slots behind each, where pushes land: an object returned on
        // another core (an async continuation, a send completion) sits there. Scanning the whole array for it read
        // up to 2048 slots, through cache lines the other cores keep writing.
        for (int r = 1; r < _counts.Length - 1; r++)
        {
            if (TryTake(slots, (int)((uint)(start + (r * RegionStride)) % (uint)length), stride, length, out obj, out found))
            {
                return Remember(ref near, found);
            }
        }

        int region = length < RegionSize ? length : RegionSize;
        return TryTake(slots, start + region, length - region, length, out obj, out found) && Remember(ref near, found);

        // The 16 slots the object lay in: a processor's run and the eight behind it.
        static bool Remember(ref int near, int found)
        {
            near = (found & ~(RegionStride - 1)) + 1;
            return true;
        }
    }

    /// <summary>Slots per processor region: eight references, 64 bytes.</summary>
    private const int RegionSize = 8;

    /// <summary>Slots between the starts of two processors' regions: 128 bytes, so no two regions share a cache line.</summary>
    private const int RegionStride = 16;

    /// <summary>Takes the first object among <paramref name="count"/> slots from <paramref name="from"/>, wrapping.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryTake(IPoolable?[] slots, int from, int count, int length, out IPoolable? obj, out int index)
    {
        for (int n = 0, i = from % length; n < count; n++, i = i + 1 == length ? 0 : i + 1)
        {
            IPoolable? candidate = Volatile.Read(ref slots[i]);
            if (candidate != null && Interlocked.CompareExchange(ref slots[i], null, candidate) == candidate)
            {
                obj = candidate;
                index = i;
                return true;
            }
        }

        obj = null;
        index = 0;
        return false;
    }

    /// <summary>
    /// Clears all objects from this pool.
    /// </summary>
    /// <returns>The number of objects removed.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Clear()
    {
        _ = Interlocked.Increment(ref _clearGeneration);

        IPoolable?[] slots = _slots;
        int removed = 0;

        // Atomically null each slot and count what was taken out: a push that lands meanwhile stays counted.
        for (int i = 0; i < slots.Length; i++)
        {
            if (Interlocked.Exchange(ref slots[i], null) != null)
            {
                removed++;
            }
        }

        _ = Interlocked.Add(ref _removed, removed);
        return removed;
    }

    /// <summary>
    /// Trims the pool to a target size based on a percentage of the maximum capacity.
    /// </summary>
    /// <param name="percentage">
    /// The percentage of the maximum capacity to keep (0-100).
    /// <list type="bullet">
    ///   <item><description><c>0</c> = no trim (pool is at or below its safety floor).</description></item>
    ///   <item><description><c>1–99</c> = keep <c>percentage</c>% of <see cref="MaxCapacity"/>.</description></item>
    ///   <item><description><c>100</c> = keep up to full <see cref="MaxCapacity"/>.</description></item>
    ///   <item><description><c>&lt; 0</c> = clear all objects.</description></item>
    /// </list>
    /// </param>
    /// <param name="decayFactor">Fraction of excess objects to remove (0.0-1.0). Default is 1.0 (remove all excess).</param>
    /// <returns>The number of objects removed.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public int Trim(int percentage, double decayFactor = 1.0)
    {
        if (percentage < 0)
        {
            return this.Clear();
        }

        if (percentage == 0)
        {
            return 0; // Safety floor reached — retain all available objects.
        }

        int max = Volatile.Read(ref _maxCapacity);
        int targetSize = percentage >= 100
            ? max
            : max * percentage / 100;

        // What is thrown away is decided by what is there to throw away: the occupied slots, not the figure, which
        // can read high while objects change processors.
        IPoolable?[] slots = _slots;
        int currentCount = 0;
        foreach (IPoolable? slot in slots)
        {
            if (slot is not null)
            {
                currentCount++;
            }
        }

        if (currentCount <= targetSize)
        {
            return 0;
        }

        int excess = currentCount - targetSize;
        int toRemove = decayFactor >= 1.0
            ? excess
            : System.Math.Max(1, (int)(excess * decayFactor));

        int removed = RemoveObjects(slots, toRemove);

        // Count each actually removed slot.
        _ = Interlocked.Add(ref _removed, removed);

        return removed;

        static int RemoveObjects(IPoolable?[] slots, int count)
        {
            int removed = 0;

            for (int i = 0; i < slots.Length && removed < count; i++)
            {
                if (Interlocked.Exchange(ref slots[i], null) != null)
                {
                    removed++;
                }
            }

            return removed;
        }
    }

    /// <summary>
    /// Gets the objects in this pool as an array.
    /// </summary>
    /// <remarks>This is primarily for diagnostic purposes and should not be used in performance-critical code.</remarks>
    /// <returns>An array containing the objects in this pool.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public IPoolable[] ToArray()
    {
        IPoolable?[] slots = _slots;
        System.Collections.Generic.List<IPoolable> result = [];

        for (int i = 0; i < slots.Length; i++)
        {
            IPoolable? candidate = Volatile.Read(ref slots[i]);
            if (candidate != null)
            {
                result.Add(candidate);
            }
        }

        return [.. result];
    }

    #endregion Public Methods

    /// <summary>Gets the count slot of a processor.</summary>
    // Slot 0 is never used: it shares a cache line with the array's length, which every core reads for the bounds
    // check, so a core writing it slowed down every other core's access to the array.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref CountSlot SlotOf(int processor) => ref _counts[(processor & (_counts.Length - 2)) + 1];

    // For "is it empty" and "is it full" only, never a figure: it reads high by every return made between its two
    // passes, without bound.
    private long HeldForEmptyAndFullChecks()
    {
        // All taken before all put in, so that a pool that holds something never reads empty.
        // A span, without bounds checks: an empty pool is summed on every miss.
        System.Span<CountSlot> slots = _counts.AsSpan(1);
        long taken = Volatile.Read(ref _removed);
        foreach (ref CountSlot slot in slots)
        {
            taken += Volatile.Read(ref slot.Taken);
        }

        long put = Volatile.Read(ref _added);
        foreach (ref CountSlot slot in slots)
        {
            put += Volatile.Read(ref slot.Put);
        }

        return put - taken;
    }

    /// <summary>A power of two of at least the processor count, capped at 64.</summary>
    private static int CountSlotCount()
        => (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)System.Math.Clamp(System.Environment.ProcessorCount, 1, 64));

    /// <summary>
    /// The counts of one processor. 128 bytes apart from the next slot's: an array's elements start 16 bytes into the
    /// object, which is not cache-line aligned, so 64-byte slots straddled two lines and each line was shared by two
    /// processors' slots. The misses have a line of their own: an empty pool is told from <see cref="Taken"/> and
    /// <see cref="Put"/> on every miss, and beside them the misses made every processor's miss wait for the others'.
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 256)]
    private struct CountSlot
    {
        /// <summary>Rents served by the pool.</summary>
        [System.Runtime.InteropServices.FieldOffset(0)]
        public long Taken;

        /// <summary>Returns the pool stored.</summary>
        [System.Runtime.InteropServices.FieldOffset(8)]
        public long Put;

        /// <summary>See <see cref="TryPopElsewhere"/>.</summary>
        [System.Runtime.InteropServices.FieldOffset(16)]
        public int Near;

        [System.Runtime.InteropServices.FieldOffset(128)]
        public long Missed;

        // Beside the misses, on the line no rent or return reads: a return through a thread-local slot asks whether
        // the pool is empty, which reads the first line of every processor.
        [System.Runtime.InteropServices.FieldOffset(136)]
        public long CacheTaken;

        [System.Runtime.InteropServices.FieldOffset(144)]
        public long CachePut;
    }
}
