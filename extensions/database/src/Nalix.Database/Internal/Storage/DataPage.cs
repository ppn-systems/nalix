// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Stores typed <typeparamref name="TRow"/> values inside pooled <see cref="ArrayPool{T}.Shared"/> arrays
/// with a bitset occupancy mask and ABA generation counters.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
internal sealed class DataPage<TRow> : IDisposable
    where TRow : struct
{
    private readonly TRow[] _slots;
    private readonly ulong[] _occupiedBits;
    private readonly ushort[] _generations;
    private readonly ushort[] _freeStack;
    private readonly ushort[] _freePos;
    private int _freeTop;
    private int _liveRowCount;
    private bool _disposed;

    public uint PageId { get; }

    public int CapacitySlots { get; }

    public int LiveRowCount => _liveRowCount;

    public bool HasFreeSlot => _freeTop > 0;

    public DataPage(uint pageId, int capacitySlots)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacitySlots, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacitySlots, ushort.MaxValue);

        this.PageId = pageId;
        this.CapacitySlots = capacitySlots;
        _slots = ArrayPool<TRow>.Shared.Rent(capacitySlots);
        _occupiedBits = new ulong[(capacitySlots + 63) >> 6];
        _generations = new ushort[capacitySlots];
        _freeStack = new ushort[capacitySlots];
        _freePos = new ushort[capacitySlots];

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
        => _slots[slotIndex] = row;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetRow(ushort slotIndex, ushort expectedGeneration, out TRow row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IsSlotValid(slotIndex, expectedGeneration))
        {
            row = default;
            return false;
        }

        row = _slots[slotIndex];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TRow GetRowRef(ushort slotIndex, ushort expectedGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IsSlotValid(slotIndex, expectedGeneration))
        {
            throw new InvalidOperationException("Attempted to access an invalid or stale row slot.");
        }

        return ref _slots[slotIndex];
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
        if (RuntimeHelpers.IsReferenceOrContainsReferences<TRow>())
        {
            _slots[slotIndex] = default;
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
        _slots[slotIndex] = row;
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
        ArrayPool<TRow>.Shared.Return(_slots, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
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
}
