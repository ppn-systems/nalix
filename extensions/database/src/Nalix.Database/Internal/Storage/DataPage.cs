// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nalix.Database.Internal.Storage;

internal delegate int RowVariableBytesSelector<TRow>(in TRow row)
    where TRow : struct;

/// <summary>
/// Stores typed <typeparamref name="TRow"/> values inside pooled <see cref="ArrayPool{T}.Shared"/> arrays
/// with a bitset occupancy mask, ABA generation counters, and optional transparent cold-page eviction.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
internal sealed class DataPage<TRow> : IDisposable
    where TRow : struct
{
    private static long s_accessClock;

    private readonly Lock? _pageGate;
    private readonly Func<uint, TRow[]>? _faultLoader;
    private readonly TieredPageEvictor<TRow>? _evictor;
    private readonly Action<long>? _residentBytesDelta;
    private readonly Action<uint>? _swapDeleter;
    private readonly Action<int>? _evictedPageDelta;
    private readonly RowVariableBytesSelector<TRow>? _rowVariableBytesSelector;
    private readonly int[]? _slotExtraBytes;
    private readonly long _residentBytes;
    private long _variablePayloadBytes;
    private TRow[]? _slots;
    private CowPageSlab<TRow>? _cowSlab;
    private readonly ulong[] _occupiedBits;
    private readonly ushort[] _generations;
    private readonly ushort[] _freeStack;
    private readonly ushort[] _freePos;
    private int _freeTop;
    private int _liveRowCount;
    private long _lastAccessSequence;
    private bool _dirtySwap;
    private bool _hasSwapFile;
    private bool _disposed;

    public uint PageId { get; }

    public int CapacitySlots { get; }

    public int LiveRowCount => _liveRowCount;

    public bool HasFreeSlot => _freeTop > 0;

    public bool IsResident => Volatile.Read(ref _slots) is not null;

    public bool HasSwapFile => _hasSwapFile;

    public long LastAccessSequence => Volatile.Read(ref _lastAccessSequence);

    public long ResidentBytes => this.TotalResidentBytes;

    private long TotalResidentBytes => _residentBytes + _variablePayloadBytes;

    public DataPage(
        uint pageId,
        int capacitySlots,
        Func<uint, TRow[]>? faultLoader = null,
        TieredPageEvictor<TRow>? evictor = null,
        Action<long>? residentBytesDelta = null,
        Action<uint>? swapDeleter = null,
        Action<int>? evictedPageDelta = null,
        RowVariableBytesSelector<TRow>? rowVariableBytesSelector = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacitySlots, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacitySlots, ushort.MaxValue);

        this.PageId = pageId;
        this.CapacitySlots = capacitySlots;
        _slots = ArrayPool<TRow>.Shared.Rent(capacitySlots);
        _cowSlab = new CowPageSlab<TRow>(_slots);
        _occupiedBits = new ulong[(capacitySlots + 63) >> 6];
        _generations = new ushort[capacitySlots];
        _freeStack = new ushort[capacitySlots];
        _freePos = new ushort[capacitySlots];

        if (faultLoader is not null && evictor is not null)
        {
            _pageGate = new Lock();
            _faultLoader = faultLoader;
            _evictor = evictor;
            _residentBytesDelta = residentBytesDelta;
            _swapDeleter = swapDeleter;
            _evictedPageDelta = evictedPageDelta;
            _rowVariableBytesSelector = rowVariableBytesSelector;
            if (_rowVariableBytesSelector is not null)
            {
                _slotExtraBytes = new int[capacitySlots];
            }

            _residentBytes = (long)capacitySlots * Math.Max(16, Unsafe.SizeOf<TRow>());
            _dirtySwap = true;
            _lastAccessSequence = Interlocked.Increment(ref s_accessClock);
            _residentBytesDelta?.Invoke(_residentBytes);
        }

        for (int i = 0; i < capacitySlots; i++)
        {
            ushort slot = (ushort)(capacitySlots - 1 - i);
            _generations[i] = 1;
            _freeStack[i] = slot;
            _freePos[slot] = (ushort)i;
        }

        _freeTop = capacitySlots;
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

        slotIndex = _freeStack[--_freeTop];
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
            _dirtySwap = true;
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
    public bool TryGetResidentRow(ushort slotIndex, ushort expectedGeneration, out TRow row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IsSlotValid(slotIndex, expectedGeneration))
        {
            row = default;
            return false;
        }

        TRow[]? slots = Volatile.Read(ref _slots);
        if (slots is not null)
        {
            if (_pageGate is not null)
            {
                Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
            }

            row = slots[slotIndex];
            return true;
        }

        row = default;
        return false;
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
            _dirtySwap = true;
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

        this.ClearBit(slotIndex);
        TRow[]? slots = Volatile.Read(ref _slots);
        if (slots is not null && RuntimeHelpers.IsReferenceOrContainsReferences<TRow>())
        {
            slots = this.EnsureWritableSlots();
            slots[slotIndex] = default;
        }

        if (_pageGate is not null)
        {
            _dirtySwap = true;
            if (_slotExtraBytes is not null)
            {
                int oldExtra = _slotExtraBytes[slotIndex];
                if (oldExtra != 0)
                {
                    _slotExtraBytes[slotIndex] = 0;
                    _variablePayloadBytes -= oldExtra;
                    if (Volatile.Read(ref _slots) is not null)
                    {
                        _residentBytesDelta?.Invoke(-oldExtra);
                    }
                }
            }
        }

        ushort nextGen = unchecked((ushort)(expectedGeneration + 1));
        _generations[slotIndex] = nextGen == 0 ? (ushort)1 : nextGen;
        _freePos[slotIndex] = (ushort)_freeTop;
        _freeStack[_freeTop++] = slotIndex;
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

        int pos = _freePos[slotIndex];
        int lastIdx = --_freeTop;
        if (pos != lastIdx)
        {
            ushort swapped = _freeStack[lastIdx];
            _freeStack[pos] = swapped;
            _freePos[swapped] = (ushort)pos;
        }

        _generations[slotIndex] = generation == 0 ? (ushort)1 : generation;
        this.SetBit(slotIndex);
        _liveRowCount++;
        slots[slotIndex] = row;
        if (_pageGate is not null)
        {
            _dirtySwap = true;
            this.UpdateSlotExtraBytes(slotIndex, in row, reportDelta: true);
        }
    }

    public bool TryEvict()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_pageGate is null || _slots is null)
        {
            return false;
        }

        if (_liveRowCount == 0)
        {
            if (_hasSwapFile)
            {
                _hasSwapFile = false;
                this.DeleteSwapFileBestEffort();
            }

            Volatile.Write(ref _slots, null);
            _cowSlab?.Release();
            _cowSlab = null;
            _residentBytesDelta?.Invoke(-this.TotalResidentBytes);
            return true;
        }

        if (_dirtySwap || !_hasSwapFile)
        {
            _evictor!(this.PageId, _slots, _occupiedBits, _liveRowCount);
            _hasSwapFile = true;
            _dirtySwap = false;
        }

        Volatile.Write(ref _slots, null);
        _cowSlab?.Release();
        _cowSlab = null;
        _residentBytesDelta?.Invoke(-this.TotalResidentBytes);
        return true;
    }

    public bool ReleaseCleanSwap()
    {
        if (_pageGate is null || _slots is null)
        {
            return false;
        }

        lock (_pageGate)
        {
            if (_dirtySwap || !_hasSwapFile || _slots is null)
            {
                return false;
            }

            Volatile.Write(ref _slots, null);
            _cowSlab?.Release();
            _cowSlab = null;
            _residentBytesDelta?.Invoke(-this.TotalResidentBytes);
            return true;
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

        _ = this.EnsureSlots();
        CowPageSlab<TRow> slab = _cowSlab!;
        slab.AddRef();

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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private TRow[] FaultInSlotsSlow()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_pageGate!)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots is not null)
            {
                Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
                return _slots;
            }

            if (!_hasSwapFile)
            {
                TRow[] empty = ArrayPool<TRow>.Shared.Rent(this.CapacitySlots);
                if (RuntimeHelpers.IsReferenceOrContainsReferences<TRow>())
                {
                    Array.Clear(empty, 0, this.CapacitySlots);
                }

                _dirtySwap = true;
                _cowSlab = new CowPageSlab<TRow>(empty);
                Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
                Volatile.Write(ref _slots, empty);
                _residentBytesDelta?.Invoke(this.TotalResidentBytes);
                return empty;
            }

            TRow[] hydrated = _faultLoader!(this.PageId);
            _dirtySwap = false;
            _cowSlab = new CowPageSlab<TRow>(hydrated);
            Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
            Volatile.Write(ref _slots, hydrated);
            _residentBytesDelta?.Invoke(this.TotalResidentBytes);
            return hydrated;
        }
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
        TRow[]? slots = Interlocked.Exchange(ref _slots, null);
        if (slots is not null)
        {
            if (_pageGate is not null)
            {
                _residentBytesDelta?.Invoke(-this.TotalResidentBytes);
            }

            _cowSlab?.Release();
            _cowSlab = null;
            if (_hasSwapFile)
            {
                _hasSwapFile = false;
                this.DeleteSwapFileBestEffort();
            }
        }
        else if (_hasSwapFile)
        {
            _hasSwapFile = false;
            this.DeleteSwapFileBestEffort();
            _evictedPageDelta?.Invoke(-1);
        }
    }

    private void DeleteSwapFileBestEffort()
    {
        if (_swapDeleter is null)
        {
            return;
        }

        try
        {
            _swapDeleter(this.PageId);
        }
        catch (IOException)
        {
        }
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
        if (_slotExtraBytes is null || _rowVariableBytesSelector is null)
        {
            return;
        }

        int newExtra = _rowVariableBytesSelector(in row);
        int oldExtra = _slotExtraBytes[slotIndex];
        if (newExtra == oldExtra)
        {
            return;
        }

        _slotExtraBytes[slotIndex] = newExtra;
        long delta = (long)newExtra - oldExtra;
        _variablePayloadBytes += delta;
        if (reportDelta)
        {
            _residentBytesDelta?.Invoke(delta);
        }
    }
}
