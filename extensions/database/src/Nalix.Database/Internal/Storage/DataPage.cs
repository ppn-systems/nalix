// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nalix.Database.Internal.Snapshots;

namespace Nalix.Database.Internal.Storage;

internal delegate int RowVariableBytesSelector<TRow>(in TRow row)
    where TRow : struct;

/// <summary>
/// Page state restored from a committed snapshot directory: the page starts evicted and is faulted from <see cref="Block"/> on first use.
/// </summary>
/// <param name="OccupiedBits">The occupancy bitset (owned by the page afterwards).</param>
/// <param name="Generations">The per-slot ABA generations (owned by the page afterwards).</param>
/// <param name="LiveRowCount">The number of occupied slots.</param>
/// <param name="Block">The snapshot block holding the rows, or <see langword="null"/> for an empty page.</param>
internal readonly record struct SnapshotPageInit(ulong[] OccupiedBits, ushort[] Generations, int LiveRowCount, SnapshotPageBlock? Block);

/// <summary>
/// Stores typed <typeparamref name="TRow"/> values inside pooled <see cref="ArrayPool{T}.Shared"/> arrays
/// with a bitset occupancy mask, ABA generation counters, and optional transparent cold-page eviction.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
internal sealed partial class DataPage<TRow> : IDisposable
    where TRow : struct
{
    private static long s_accessClock;

    private readonly Lock? _pageGate;
    private readonly ITieredPageBacking<TRow>? _backing;
    private readonly RowVariableBytesSelector<TRow>? _rowVariableBytesSelector;
    private int[]? _slotExtraBytes;
    private readonly long _residentBytes;
    private long _variablePayloadBytes;
    private TRow[]? _slots;
    private CowPageSlab<TRow>? _cowSlab;
    private readonly ulong[] _occupiedBits;
    private readonly ushort[] _generations;
    private ushort[]? _freeStack;
    private ushort[]? _freePos;
    private int _freeTop;
    private int _liveRowCount;
    private long _lastAccessSequence;
    private SnapshotPageBlock? _block;
    private bool _dirtySwap;
    private bool _dirtySnapshot;
    private bool _extraBytesKnown = true;
    private bool _hasSwapFile;
    private bool _disposed;

    public uint PageId { get; }

    public int CapacitySlots { get; }

    public int LiveRowCount => _liveRowCount;

    public bool HasFreeSlot => _freeTop > 0;

    public bool IsResident => Volatile.Read(ref _slots) is not null;

    /// <summary>Gets a value indicating whether the page content equals the snapshot block it was loaded from or last written to.</summary>
    public bool IsSnapshotClean => !_dirtySnapshot && _block is not null;

    /// <summary>Gets a value indicating whether an evicted page can be read back from the swap segment or the snapshot.</summary>
    public bool HasBackingCopy => _hasSwapFile || this.IsSnapshotClean;

    public long LastAccessSequence => Volatile.Read(ref _lastAccessSequence);

    public long ResidentBytes => this.TotalResidentBytes;

    private long TotalResidentBytes => _residentBytes + _variablePayloadBytes;

    public DataPage(
        uint pageId,
        int capacitySlots,
        ITieredPageBacking<TRow>? backing = null,
        RowVariableBytesSelector<TRow>? rowVariableBytesSelector = null,
        SnapshotPageInit? snapshotInit = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacitySlots, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacitySlots, ushort.MaxValue);
        if (snapshotInit is not null && backing is null)
        {
            throw new ArgumentException("A page restored from a snapshot needs a tiered backing.", nameof(snapshotInit));
        }

        this.PageId = pageId;
        this.CapacitySlots = capacitySlots;

        if (snapshotInit is { } init)
        {
            _occupiedBits = init.OccupiedBits;
            _generations = init.Generations;
            _liveRowCount = init.LiveRowCount;
            _block = init.Block;
        }
        else
        {
            _slots = ArrayPool<TRow>.Shared.Rent(capacitySlots);
            _cowSlab = new CowPageSlab<TRow>(_slots);
            _occupiedBits = new ulong[(capacitySlots + 63) >> 6];
            _generations = new ushort[capacitySlots];
            Array.Fill(_generations, (ushort)1);
        }

        if (backing is not null)
        {
            _pageGate = new Lock();
            _backing = backing;
            _rowVariableBytesSelector = rowVariableBytesSelector;
            if (_rowVariableBytesSelector is not null)
            {
                if (snapshotInit is null)
                {
                    _slotExtraBytes = new int[capacitySlots];
                }

                _extraBytesKnown = snapshotInit is null;
            }

            _residentBytes = (long)capacitySlots * Math.Max(16, Unsafe.SizeOf<TRow>());
            _lastAccessSequence = Interlocked.Increment(ref s_accessClock);
            if (snapshotInit is null)
            {
                _dirtySwap = true;
                _dirtySnapshot = true;
                backing.AddResidentBytes(_residentBytes);
            }
            else if (_liveRowCount > 0)
            {
                backing.AddEvictedPages(1);
            }
        }

        if (_liveRowCount < capacitySlots)
        {
            _freeStack = new ushort[capacitySlots];
            _freePos = new ushort[capacitySlots];
            for (int slot = capacitySlots - 1; slot >= 0; slot--)
            {
                if (!this.IsBitSet((ushort)slot))
                {
                    _freePos[slot] = (ushort)_freeTop;
                    _freeStack[_freeTop++] = (ushort)slot;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAllocateSlot(out ushort slotIndex, out ushort generation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_freeTop == 0)
        {
            slotIndex = 0;
            generation = 0;
            return false;
        }

        if (_pageGate is not null)
        {
            // Fault in or allocate the writable slot array before mutating metadata so a fault-in failure leaves
            // occupancy/live counts intact and RecomputeSlotExtraBytes never reads an uninitialized new slot.
            _ = this.EnsureWritableSlots();
        }

        slotIndex = _freeStack![--_freeTop];
        generation = _generations[slotIndex];
        this.SetBit(slotIndex);
        _liveRowCount++;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetRowUnchecked(ushort slotIndex, in TRow row)
    {
        TRow[] slots = this.EnsureWritableSlots();
        slots[slotIndex] = row;
        if (_pageGate is not null)
        {
            this.MarkDirty();
            this.UpdateSlotExtraBytes(slotIndex, in row, reportDelta: true);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void NotifyRowUpdated(ushort slotIndex, in TRow updatedRow)
    {
        if (_slotExtraBytes is not null)
        {
            this.UpdateSlotExtraBytes(slotIndex, in updatedRow, reportDelta: Volatile.Read(ref _slots) is not null);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetRow(ushort slotIndex, ushort expectedGeneration, out TRow row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IsSlotValid(slotIndex, expectedGeneration))
        {
            row = default;
            return false;
        }

        TRow[] slots = this.EnsureSlots();
        row = slots[slotIndex];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref readonly TRow GetRowReadOnlyRef(ushort slotIndex, ushort expectedGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IsSlotValid(slotIndex, expectedGeneration))
        {
            throw new InvalidOperationException("Attempted to access an invalid or stale row slot.");
        }

        TRow[] slots = this.EnsureSlots();
        return ref slots[slotIndex];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TRow GetRowRef(ushort slotIndex, ushort expectedGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IsSlotValid(slotIndex, expectedGeneration))
        {
            throw new InvalidOperationException("Attempted to access an invalid or stale row slot.");
        }

        TRow[] slots = this.EnsureWritableSlots();
        if (_pageGate is not null)
        {
            this.MarkDirty();
        }

        return ref slots[slotIndex];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void FreeSlot(ushort slotIndex, ushort expectedGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IsSlotValid(slotIndex, expectedGeneration))
        {
            throw new InvalidOperationException("Attempted to free an invalid or stale row slot.");
        }

        if (_pageGate is not null && Volatile.Read(ref _slots) is null)
        {
            if (_liveRowCount > 1)
            {
                // Fault in the remaining rows before marking the page dirty; otherwise HasBackingCopy would turn false while evicted.
                _ = this.EnsureWritableSlots();
            }
            else
            {
                bool hadBacking = this.HasBackingCopy;
                if (_hasSwapFile)
                {
                    _hasSwapFile = false;
                    this.DeleteSwapFileBestEffort();
                }

                _block = null;
                _extraBytesKnown = true;
                if (hadBacking)
                {
                    _backing!.AddEvictedPages(-1);
                }
            }
        }

        this.ClearBit(slotIndex);
        TRow[]? slots = Volatile.Read(ref _slots);
        if (slots is not null && RuntimeHelpers.IsReferenceOrContainsReferences<TRow>())
        {
            slots = this.EnsureWritableSlots();
            slots[slotIndex] = default;
        }

        if (_pageGate is not null)
        {
            this.MarkDirty();
            if (_slotExtraBytes is not null)
            {
                int oldExtra = _slotExtraBytes[slotIndex];
                if (oldExtra != 0)
                {
                    _slotExtraBytes[slotIndex] = 0;
                    _variablePayloadBytes -= oldExtra;
                    if (Volatile.Read(ref _slots) is not null)
                    {
                        _backing!.AddResidentBytes(-oldExtra);
                    }
                }
            }
        }

        _freeStack ??= new ushort[this.CapacitySlots];
        _freePos ??= new ushort[this.CapacitySlots];
        this.PushFreeSlot(slotIndex, expectedGeneration);
        _liveRowCount--;
    }

    public void RestoreSlotAt(ushort slotIndex, ushort generation, in TRow row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (slotIndex >= this.CapacitySlots)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex));
        }

        if (this.IsBitSet(slotIndex))
        {
            throw new InvalidOperationException($"Slot {slotIndex} is already occupied.");
        }

        TRow[] slots = this.EnsureWritableSlots();

        int pos = _freePos![slotIndex];
        int lastIdx = --_freeTop;
        if (pos != lastIdx)
        {
            ushort swapped = _freeStack![lastIdx];
            _freeStack[pos] = swapped;
            _freePos[swapped] = (ushort)pos;
        }

        _generations[slotIndex] = generation == 0 ? (ushort)1 : generation;
        this.SetBit(slotIndex);
        _liveRowCount++;
        slots[slotIndex] = row;
        if (_pageGate is not null)
        {
            this.MarkDirty();
            this.UpdateSlotExtraBytes(slotIndex, in row, reportDelta: true);
        }
    }


    public bool TryCaptureMvccPin(out MvccPagePin<TRow> pin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_liveRowCount == 0)
        {
            pin = default;
            return false;
        }

        CowPageSlab<TRow> slab;
        if (_pageGate is null)
        {
            slab = _cowSlab!;
            slab.AddRef();
        }
        else
        {
            // Load and pin under one gate: a concurrent reader may otherwise evict the page in between.
            lock (_pageGate)
            {
                _ = this.FaultInSlots();
                slab = _cowSlab!;
                slab.AddRef();
            }

            _backing!.OnPageLoaded();
        }

        int wordCount = _occupiedBits.Length;
        ulong[] bitsCopy = ArrayPool<ulong>.Shared.Rent(wordCount);
        Array.Copy(_occupiedBits, bitsCopy, wordCount);
        pin = new MvccPagePin<TRow>(slab, bitsCopy, wordCount, this.CapacitySlots);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TRow[] EnsureWritableSlots()
    {
        TRow[] current = this.EnsureSlots();
        if (_cowSlab is { IsShared: true } shared)
        {
            TRow[] copy = ArrayPool<TRow>.Shared.Rent(this.CapacitySlots);
            Array.Copy(current, copy, this.CapacitySlots);
            _cowSlab = new CowPageSlab<TRow>(copy);
            Volatile.Write(ref _slots, copy);
            shared.Release();
            return copy;
        }

        return current;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TRow[] EnsureSlots()
    {
        TRow[]? slots = Volatile.Read(ref _slots);
        if (slots is not null)
        {
            if (_pageGate is not null)
            {
                Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
            }

            return slots;
        }

        return this.FaultInSlotsSlow();
    }



    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetNextLiveSlot(ref int wordIndex, ref ulong currentWord, out ushort slotIndex, out ushort generation)
    {
        while (true)
        {
            if (currentWord != 0UL)
            {
                int bit = BitOperations.TrailingZeroCount(currentWord);
                currentWord &= currentWord - 1UL;
                slotIndex = (ushort)((wordIndex << 6) + bit);
                generation = _generations[slotIndex];
                return true;
            }

            wordIndex++;
            if (wordIndex >= _occupiedBits.Length)
            {
                slotIndex = 0;
                generation = 0;
                return false;
            }

            currentWord = _occupiedBits[wordIndex];
        }
    }

    public void BeginLiveEnumeration(out int wordIndex, out ulong currentWord)
    {
        wordIndex = 0;
        currentWord = _occupiedBits.Length > 0 ? _occupiedBits[0] : 0UL;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        bool evictedWithBacking = Volatile.Read(ref _slots) is null && this.HasBackingCopy;
        TRow[]? slots = Interlocked.Exchange(ref _slots, null);
        if (slots is not null)
        {
            if (_pageGate is not null)
            {
                _backing!.AddResidentBytes(-this.TotalResidentBytes);
            }

            _cowSlab?.Release();
            _cowSlab = null;
        }
        else if (evictedWithBacking)
        {
            _backing!.AddEvictedPages(-1);
        }

        if (_hasSwapFile)
        {
            _hasSwapFile = false;
            this.DeleteSwapFileBestEffort();
        }

        _block = null;
    }

    /// <summary>Puts a slot on the free stack under its next generation, so that addresses of the old row stay invalid.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushFreeSlot(ushort slotIndex, ushort generation)
    {
        ushort nextGen = unchecked((ushort)(generation + 1));
        _generations[slotIndex] = nextGen == 0 ? (ushort)1 : nextGen;
        _freePos![slotIndex] = (ushort)_freeTop;
        _freeStack![_freeTop++] = slotIndex;
    }

    private void MarkDirty()
    {
        _dirtySwap = true;
        _dirtySnapshot = true;
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsSlotValid(ushort slotIndex, ushort expectedGeneration)
        => slotIndex < this.CapacitySlots &&
           expectedGeneration != 0 &&
           _generations[slotIndex] == expectedGeneration &&
           this.IsBitSet(slotIndex);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsBitSet(ushort slotIndex)
        => (_occupiedBits[slotIndex >> 6] & (1UL << (slotIndex & 63))) != 0UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetBit(ushort slotIndex)
        => _occupiedBits[slotIndex >> 6] |= 1UL << (slotIndex & 63);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearBit(ushort slotIndex)
        => _occupiedBits[slotIndex >> 6] &= ~(1UL << (slotIndex & 63));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UpdateSlotExtraBytes(ushort slotIndex, in TRow row, bool reportDelta)
    {
        if (_rowVariableBytesSelector is null)
        {
            return;
        }

        int[] slotExtra = _slotExtraBytes ??= new int[this.CapacitySlots];
        int newExtra = _rowVariableBytesSelector(in row);
        int oldExtra = slotExtra[slotIndex];
        if (newExtra == oldExtra)
        {
            return;
        }

        slotExtra[slotIndex] = newExtra;
        long delta = (long)newExtra - oldExtra;
        _variablePayloadBytes += delta;
        if (reportDelta)
        {
            _backing?.AddResidentBytes(delta);
        }
    }
}
