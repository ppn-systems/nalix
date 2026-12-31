// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

#pragma warning disable CS8714

/// <summary>
/// Hybrid <c>O(1)</c> key-to-<see cref="RowAddress"/> map using a sliding-window, page-reclaiming
/// 2-level direct paged array for non-negative integer keys and falling back cleanly to a
/// <see cref="Dictionary{TKey, TValue}"/> for negative, out-of-window, or non-integer keys.
/// </summary>
/// <typeparam name="TKey">The key type.</typeparam>
/// <remarks>Infrastructure type used by <c>Nalix.Database</c>; not intended for direct use.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DirectKeyMap<TKey>
{
    private const int PageShift = 10;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;
    private const int MaxWindowPages = 65_536;
    private const int MaxPooledPages = 8;

    private static readonly bool s_supportsDirect =
        typeof(TKey) == typeof(byte) ||
        typeof(TKey) == typeof(sbyte) ||
        typeof(TKey) == typeof(ushort) ||
        typeof(TKey) == typeof(short) ||
        typeof(TKey) == typeof(uint) ||
        typeof(TKey) == typeof(int) ||
        typeof(TKey) == typeof(ulong) ||
        typeof(TKey) == typeof(long);

    private readonly IEqualityComparer<TKey>? _comparer;
    private readonly bool _useDirect;
    private RowAddress[]?[]? _pages;
    private ushort[]? _pageCounts;
    private Stack<RowAddress[]>? _freePages;
    private long _basePageIndex;
    private int _windowPageCount;
    private int _allocatedPageCount;
    private int _directCount;
    private Dictionary<TKey, RowAddress>? _sparseMap;

    /// <summary>
    /// Initializes a new instance of the <see cref="DirectKeyMap{TKey}"/> class.
    /// </summary>
    /// <param name="comparer">Optional equality comparer used by the sparse dictionary fallback.</param>
    public DirectKeyMap(IEqualityComparer<TKey>? comparer = null)
    {
        _comparer = comparer;
        _useDirect = s_supportsDirect && (comparer is null || ReferenceEquals(comparer, EqualityComparer<TKey>.Default));
    }

    /// <summary>
    /// Gets the total number of mapped keys across both direct pages and sparse fallback storage.
    /// </summary>
    public int Count => _directCount + (_sparseMap?.Count ?? 0);

    /// <summary>
    /// Gets the number of inner direct pages currently allocated in memory.
    /// </summary>
    public int AllocatedDirectPageCount => _allocatedPageCount;

    /// <summary>
    /// Estimates the managed heap held by this map: the allocated (and pooled) direct pages plus the sparse
    /// dictionary. The value is a model-based estimate, not an exact measurement.
    /// </summary>
    /// <returns>The estimated size in bytes.</returns>
    public long EstimateResidentBytes()
    {
        long pageBytes = 24L + ((long)PageSize * Unsafe.SizeOf<RowAddress>());
        long bytes = (_allocatedPageCount + (_freePages?.Count ?? 0)) * pageBytes;
        if (_pages is not null)
        {
            bytes += 24L + ((long)_pages.Length * IntPtr.Size);
        }

        if (_pageCounts is not null)
        {
            bytes += 24L + ((long)_pageCounts.Length * sizeof(ushort));
        }

        if (_sparseMap is not null)
        {
            bytes += IndexMemoryEstimate.Dictionary(_sparseMap.Count, Unsafe.SizeOf<TKey>(), Unsafe.SizeOf<RowAddress>());
            if (typeof(TKey) == typeof(string))
            {
                foreach (TKey key in _sparseMap.Keys)
                {
                    bytes += IndexMemoryEstimate.KeyPayload(key);
                }
            }
        }

        return bytes;
    }

    /// <summary>
    /// Attempts to look up the <see cref="RowAddress"/> associated with <paramref name="key"/>.
    /// </summary>
    /// <param name="key">The key to locate.</param>
    /// <param name="address">Receives the mapped <see cref="RowAddress"/> if found.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(TKey key, out RowAddress address)
    {
        if (key is null)
        {
            address = RowAddress.Null;
            return false;
        }

        if (_useDirect && _directCount > 0 && TryToNonNegativeIndex(key, out ulong index))
        {
            long pageIdx = (long)(index >> PageShift);
            long rel = pageIdx - _basePageIndex;
            if ((ulong)rel < (ulong)_windowPageCount)
            {
                RowAddress[]? page = _pages![(int)rel];
                if (page is not null)
                {
                    RowAddress candidate = page[(int)(index & PageMask)];
                    if (!candidate.IsNull)
                    {
                        address = candidate;
                        return true;
                    }
                }
            }
        }

        if (_sparseMap is { Count: > 0 })
        {
            return _sparseMap.TryGetValue(key, out address);
        }

        address = RowAddress.Null;
        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="key"/> is present in the map.
    /// </summary>
    /// <param name="key">The key to check.</param>
    /// <returns><see langword="true"/> if present; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsKey(TKey key)
        => this.TryGetValue(key, out _);

    /// <summary>
    /// Attempts to add <paramref name="key"/> mapped to <paramref name="address"/>.
    /// </summary>
    /// <param name="key">The key to insert.</param>
    /// <param name="address">The physical row address.</param>
    /// <returns><see langword="true"/> if inserted; <see langword="false"/> if already present.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(TKey key, RowAddress address)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }

        if (address.IsNull)
        {
            throw new ArgumentException("RowAddress cannot be Null.", nameof(address));
        }

        if (_sparseMap is { Count: > 0 } && _sparseMap.ContainsKey(key))
        {
            return false;
        }

        if (_useDirect && TryToNonNegativeIndex(key, out ulong index))
        {
            long pageIdx = (long)(index >> PageShift);
            if (_directCount == 0 && _windowPageCount == 0)
            {
                _basePageIndex = pageIdx;
                this.EnsureWindowCapacity(1);
                _windowPageCount = 1;
            }

            long rel = pageIdx - _basePageIndex;
            if (rel >= 0 && rel < MaxWindowPages)
            {
                return this.TryAddDirectAt((int)rel, (int)(index & PageMask), address);
            }

            if (rel < 0 && _windowPageCount - rel <= MaxWindowPages)
            {
                int shift = (int)-rel;
                this.ShiftWindowRight(shift);
                _basePageIndex = pageIdx;
                return this.TryAddDirectAt(0, (int)(index & PageMask), address);
            }
        }

        _sparseMap ??= _comparer is null
            ? new Dictionary<TKey, RowAddress>()
            : new Dictionary<TKey, RowAddress>(_comparer);
        return _sparseMap.TryAdd(key, address);
    }

    /// <summary>
    /// Removes <paramref name="key"/> from the map and reclaims any newly empty direct page.
    /// </summary>
    /// <param name="key">The key to remove.</param>
    /// <returns><see langword="true"/> if removed; otherwise, <see langword="false"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(TKey key)
    {
        if (key is null)
        {
            return false;
        }

        if (_useDirect && _directCount > 0 && TryToNonNegativeIndex(key, out ulong index))
        {
            long pageIdx = (long)(index >> PageShift);
            long rel = pageIdx - _basePageIndex;
            if ((ulong)rel < (ulong)_windowPageCount)
            {
                int relIdx = (int)rel;
                RowAddress[]? page = _pages![relIdx];
                if (page is not null)
                {
                    int slot = (int)(index & PageMask);
                    if (!page[slot].IsNull)
                    {
                        page[slot] = RowAddress.Null;
                        _directCount--;
                        if (--_pageCounts![relIdx] == 0)
                        {
                            this.ReclaimPageAt(relIdx, page);
                        }

                        return true;
                    }
                }
            }
        }

        return _sparseMap is { Count: > 0 } && _sparseMap.Remove(key);
    }

    /// <summary>
    /// Removes all entries and resets the sliding window.
    /// </summary>
    public void Clear()
    {
        if (_pages is not null)
        {
            for (int i = 0; i < _windowPageCount; i++)
            {
                RowAddress[]? page = _pages[i];
                if (page is not null)
                {
                    Array.Clear(page);
                    _pages[i] = null;
                    this.PoolPage(page);
                }
            }
        }

        if (_pageCounts is not null)
        {
            Array.Clear(_pageCounts, 0, _windowPageCount);
        }

        _basePageIndex = 0;
        _windowPageCount = 0;
        _allocatedPageCount = 0;
        _directCount = 0;
        _sparseMap?.Clear();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryAddDirectAt(int relIdx, int slot, RowAddress address)
    {
        if (relIdx >= _windowPageCount)
        {
            this.EnsureWindowCapacity(relIdx + 1);
            _windowPageCount = relIdx + 1;
        }

        RowAddress[]? page = _pages![relIdx];
        if (page is null)
        {
            page = this.RentEmptyPage();
            _pages[relIdx] = page;
            _allocatedPageCount++;
        }

        if (!page[slot].IsNull)
        {
            return false;
        }

        page[slot] = address;
        _pageCounts![relIdx]++;
        _directCount++;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReclaimPageAt(int relIdx, RowAddress[] page)
    {
        _pages![relIdx] = null;
        _allocatedPageCount--;
        this.PoolPage(page);

        if (_directCount == 0)
        {
            _windowPageCount = 0;
            _basePageIndex = 0;
            return;
        }

        int leadingNulls = 0;
        while (leadingNulls < _windowPageCount && _pages[leadingNulls] is null)
        {
            leadingNulls++;
        }

        if (leadingNulls > 0)
        {
            int remaining = _windowPageCount - leadingNulls;
            Array.Copy(_pages, leadingNulls, _pages, 0, remaining);
            Array.Clear(_pages, remaining, leadingNulls);
            Array.Copy(_pageCounts!, leadingNulls, _pageCounts!, 0, remaining);
            Array.Clear(_pageCounts!, remaining, leadingNulls);
            _basePageIndex += leadingNulls;
            _windowPageCount = remaining;
        }

        while (_windowPageCount > 0 && _pages[_windowPageCount - 1] is null)
        {
            _windowPageCount--;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnsureWindowCapacity(int requiredPages)
    {
        if (_pages is null)
        {
            int cap = Math.Max(4, requiredPages);
            _pages = new RowAddress[cap][];
            _pageCounts = new ushort[cap];
            return;
        }

        if (requiredPages > _pages.Length)
        {
            int newCap = Math.Min(MaxWindowPages, Math.Max(requiredPages, _pages.Length * 2));
            Array.Resize(ref _pages, newCap);
            Array.Resize(ref _pageCounts, newCap);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ShiftWindowRight(int shift)
    {
        int newLen = _windowPageCount + shift;
        this.EnsureWindowCapacity(newLen);
        if (_windowPageCount > 0)
        {
            Array.Copy(_pages!, 0, _pages!, shift, _windowPageCount);
            Array.Clear(_pages!, 0, shift);
            Array.Copy(_pageCounts!, 0, _pageCounts!, shift, _windowPageCount);
            Array.Clear(_pageCounts!, 0, shift);
        }

        _windowPageCount = newLen;
    }

    private RowAddress[] RentEmptyPage()
        => _freePages is { Count: > 0 } ? _freePages.Pop() : new RowAddress[PageSize];

    private void PoolPage(RowAddress[] page)
    {
        _freePages ??= new Stack<RowAddress[]>(MaxPooledPages);
        if (_freePages.Count < MaxPooledPages)
        {
            _freePages.Push(page);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryToNonNegativeIndex(TKey key, out ulong index)
    {
        if (typeof(TKey) == typeof(ulong))
        {
            index = Unsafe.As<TKey, ulong>(ref key);
            return (index >> PageShift) <= long.MaxValue;
        }

        if (typeof(TKey) == typeof(long))
        {
            long i64 = Unsafe.As<TKey, long>(ref key);
            if (i64 >= 0)
            {
                index = (ulong)i64;
                return true;
            }

            index = 0UL;
            return false;
        }

        if (typeof(TKey) == typeof(uint))
        {
            index = Unsafe.As<TKey, uint>(ref key);
            return true;
        }

        if (typeof(TKey) == typeof(int))
        {
            int i32 = Unsafe.As<TKey, int>(ref key);
            if (i32 >= 0)
            {
                index = (uint)i32;
                return true;
            }

            index = 0UL;
            return false;
        }

        if (typeof(TKey) == typeof(ushort))
        {
            index = Unsafe.As<TKey, ushort>(ref key);
            return true;
        }

        if (typeof(TKey) == typeof(short))
        {
            short i16 = Unsafe.As<TKey, short>(ref key);
            if (i16 >= 0)
            {
                index = (ushort)i16;
                return true;
            }

            index = 0UL;
            return false;
        }

        if (typeof(TKey) == typeof(byte))
        {
            index = Unsafe.As<TKey, byte>(ref key);
            return true;
        }

        if (typeof(TKey) == typeof(sbyte))
        {
            sbyte i8 = Unsafe.As<TKey, sbyte>(ref key);
            if (i8 >= 0)
            {
                index = (byte)i8;
                return true;
            }

            index = 0UL;
            return false;
        }

        index = 0UL;
        return false;
    }
}
