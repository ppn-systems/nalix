// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;

namespace Nalix.Database.Memory;

/// <summary>
/// Manages fixed-size row slots inside a single rented byte slab with an occupancy bitset
/// and per-slot ABA generation counters.
/// </summary>
public sealed class DataPage : IDisposable
{
    private readonly PagePool _pool;
    private readonly byte[] _slab;
    private readonly int _slotSize;
    private readonly ulong[] _occupiedBits;
    private readonly ushort[] _generations;
    private readonly ushort[] _freeStack;
    private int _freeTop;
    private int _liveRowCount;
    private bool _disposed;

    /// <summary>
    /// Gets the zero-based page identifier.
    /// </summary>
    public uint PageId { get; }

    /// <summary>
    /// Gets the maximum number of fixed-size rows this page can store.
    /// </summary>
    public int CapacitySlots { get; }

    /// <summary>
    /// Gets the number of currently live rows in this page.
    /// </summary>
    public int LiveRowCount => _liveRowCount;

    /// <summary>
    /// Gets a value indicating whether at least one free slot is available.
    /// </summary>
    public bool HasFreeSlot => _freeTop > 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="DataPage"/> class.
    /// </summary>
    /// <param name="pageId">The page identifier.</param>
    /// <param name="slotSize">The fixed byte width of each row slot.</param>
    /// <param name="pool">The page pool supplying the underlying slab.</param>
    public DataPage(uint pageId, int slotSize, PagePool pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfLessThan(slotSize, 1);

        this.PageId = pageId;
        _pool = pool;
        _slotSize = slotSize;
        _slab = pool.Rent();

        int capacity = Math.Min(ushort.MaxValue, pool.PageSizeBytes / slotSize);
        if (capacity <= 0)
        {
            pool.Return(_slab);
            throw new ArgumentOutOfRangeException(nameof(slotSize), slotSize, "Slot size exceeds page size.");
        }

        this.CapacitySlots = capacity;
        _occupiedBits = new ulong[(capacity + 63) >> 6];
        _generations = new ushort[capacity];
        _freeStack = new ushort[capacity];

        for (int i = 0; i < capacity; i++)
        {
            _generations[i] = 1;
            _freeStack[i] = (ushort)(capacity - 1 - i);
        }

        _freeTop = capacity;
    }

    /// <summary>
    /// Allocates a free slot and returns its coordinates and writable fixed-byte span.
    /// </summary>
    public bool TryAllocateSlot(out ushort slotIndex, out ushort generation, out Span<byte> slotSpan)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_freeTop == 0)
        {
            slotIndex = 0;
            generation = 0;
            slotSpan = Span<byte>.Empty;
            return false;
        }

        slotIndex = _freeStack[--_freeTop];
        generation = _generations[slotIndex];
        this.SET_BIT(slotIndex);
        _liveRowCount++;

        slotSpan = _slab.AsSpan(slotIndex * _slotSize, _slotSize);
        slotSpan.Clear();
        return true;
    }

    /// <summary>
    /// Restores a previously deleted slot at its exact original index and generation during transaction rollback.
    /// </summary>
    public void RestoreSlotAt(ushort slotIndex, ushort generation, ReadOnlySpan<byte> fixedBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (slotIndex >= this.CapacitySlots)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex));
        }

        if (this.IS_BIT_SET(slotIndex))
        {
            throw new InvalidOperationException($"Slot {slotIndex} is already occupied.");
        }

        // Remove slotIndex from freeStack
        for (int i = _freeTop - 1; i >= 0; i--)
        {
            if (_freeStack[i] == slotIndex)
            {
                _freeStack[i] = _freeStack[--_freeTop];
                break;
            }
        }

        _generations[slotIndex] = generation == 0 ? (ushort)1 : generation;
        this.SET_BIT(slotIndex);
        _liveRowCount++;
        fixedBytes.CopyTo(_slab.AsSpan(slotIndex * _slotSize, _slotSize));
    }

    /// <summary>
    /// Frees an occupied slot and advances its generation counter (skipping zero).
    /// </summary>
    public void FreeSlot(ushort slotIndex, ushort expectedGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IS_SLOT_VALID(slotIndex, expectedGeneration))
        {
            throw new InvalidOperationException("Attempted to free an invalid or stale row slot.");
        }

        this.CLEAR_BIT(slotIndex);
        _slab.AsSpan(slotIndex * _slotSize, _slotSize).Clear();
        ushort nextGen = unchecked((ushort)(expectedGeneration + 1));
        _generations[slotIndex] = nextGen == 0 ? (ushort)1 : nextGen;
        _freeStack[_freeTop++] = slotIndex;
        _liveRowCount--;
    }

    /// <summary>
    /// Attempts to obtain a read-only view of an occupied slot matching <paramref name="expectedGeneration"/>.
    /// </summary>
    public bool TryGetSlotReadOnly(ushort slotIndex, ushort expectedGeneration, out ReadOnlySpan<byte> slotSpan)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IS_SLOT_VALID(slotIndex, expectedGeneration))
        {
            slotSpan = ReadOnlySpan<byte>.Empty;
            return false;
        }

        slotSpan = _slab.AsSpan(slotIndex * _slotSize, _slotSize);
        return true;
    }

    /// <summary>
    /// Obtains a writable view of an occupied slot matching <paramref name="expectedGeneration"/>.
    /// </summary>
    public Span<byte> GetSlotWritable(ushort slotIndex, ushort expectedGeneration)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!this.IS_SLOT_VALID(slotIndex, expectedGeneration))
        {
            throw new InvalidOperationException("Attempted to access an invalid or stale row slot.");
        }

        return _slab.AsSpan(slotIndex * _slotSize, _slotSize);
    }

    /// <summary>
    /// Enumerates all live slot indices and generations currently stored on this page.
    /// </summary>
    internal bool TryGetNextLiveSlot(ref int cursor, out ushort slotIndex, out ushort generation)
    {
        while (cursor < this.CapacitySlots)
        {
            ushort candidate = (ushort)cursor++;
            if (this.IS_BIT_SET(candidate))
            {
                slotIndex = candidate;
                generation = _generations[candidate];
                return true;
            }
        }

        slotIndex = 0;
        generation = 0;
        return false;
    }

    internal void ForEachLiveSlot(Action<ushort, ushort> visitor)
    {
        for (int wordIndex = 0; wordIndex < _occupiedBits.Length; wordIndex++)
        {
            ulong word = _occupiedBits[wordIndex];
            while (word != 0UL)
            {
                int bit = BitOperations.TrailingZeroCount(word);
                ushort slotIndex = (ushort)((wordIndex << 6) + bit);
                visitor(slotIndex, _generations[slotIndex]);
                word &= word - 1UL;
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pool.Return(_slab);
    }

    private bool IS_SLOT_VALID(ushort slotIndex, ushort expectedGeneration)
        => slotIndex < this.CapacitySlots &&
           expectedGeneration != 0 &&
           _generations[slotIndex] == expectedGeneration &&
           this.IS_BIT_SET(slotIndex);

    private bool IS_BIT_SET(ushort slotIndex)
        => (_occupiedBits[slotIndex >> 6] & (1UL << (slotIndex & 63))) != 0UL;

    private void SET_BIT(ushort slotIndex)
        => _occupiedBits[slotIndex >> 6] |= 1UL << (slotIndex & 63);

    private void CLEAR_BIT(ushort slotIndex)
        => _occupiedBits[slotIndex >> 6] &= ~(1UL << (slotIndex & 63));
}
