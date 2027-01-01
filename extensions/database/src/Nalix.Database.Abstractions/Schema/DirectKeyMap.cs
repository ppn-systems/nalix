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
    private DiskIndexStore<TKey>? _disk;
    private HashSet<TKey>? _overriddenDiskKeys;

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
    public int Count => _directCount + (_sparseMap?.Count ?? 0) + (_disk?.EntryCount ?? 0) - (_overriddenDiskKeys?.Count ?? 0);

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
            if (RuntimeHelpers.IsReferenceOrContainsReferences<TKey>())
            {
                foreach (TKey key in _sparseMap.Keys)
                {
                    bytes += IndexMemoryEstimate.KeyPayload(in key);
                }
            }
        }

        if (_overriddenDiskKeys is { Count: > 0 })
        {
            bytes += IndexMemoryEstimate.HashSet(_overriddenDiskKeys.Count, Unsafe.SizeOf<TKey>());
            if (RuntimeHelpers.IsReferenceOrContainsReferences<TKey>())
            {
                foreach (TKey key in _overriddenDiskKeys)
                {
                    bytes += IndexMemoryEstimate.KeyPayload(in key);
                }
            }
        }

        if (_disk is not null)
        {
            bytes += _disk.EstimateResidentBytes();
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

        if (_sparseMap is { Count: > 0 } && _sparseMap.TryGetValue(key, out address))
        {
            return true;
        }

        if (_disk is not null && (_overriddenDiskKeys is null || !_overriddenDiskKeys.Contains(key)))
        {
            return _disk.TryFindOrderedUnique(key, out address);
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
        if (_disk is not null &&
            key is not null &&
            (_overriddenDiskKeys is null || !_overriddenDiskKeys.Contains(key)) &&
            _disk.TryFindOrderedUnique(key, out _))
        {
            return false;
        }

        return this.TryAddInMemory(key, address);
    }

    /// <summary>
    /// Adds <paramref name="key"/> mapped to <paramref name="address"/> without reading the on-disk index snapshot, so it cannot
    /// fail on a storage error. The caller already knows that the snapshot does not map <paramref name="key"/>: it looked the key
    /// up before, or it undoes a <see cref="Remove"/>.
    /// </summary>
    /// <param name="key">The key to insert.</param>
    /// <param name="address">The physical row address.</param>
    /// <returns><see langword="true"/> if inserted; <see langword="false"/> if already present in memory.</returns>
    public bool TryAddInMemory(TKey key, RowAddress address)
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

        if (_sparseMap is { Count: > 0 } && _sparseMap.Remove(key))
        {
            return true;
        }

        if (_disk is not null &&
            (_overriddenDiskKeys is null || !_overriddenDiskKeys.Contains(key)) &&
            _disk.TryFindOrderedUnique(key, out _))
        {
            _overriddenDiskKeys ??= _comparer is null
                ? []
                : new HashSet<TKey>(_comparer);
            _ = _overriddenDiskKeys.Add(key);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets a value indicating whether this map is currently backed by an on-disk index snapshot.
    /// </summary>
    public bool HasDiskSnapshot => _disk is not null;

    /// <summary>
    /// Removes all entries and resets the sliding window.
    /// </summary>
    public void Clear()
    {
        this.ClearOverlay();
        _ = _disk?.EvictCachedBlocks();
        _disk = null;
        _overriddenDiskKeys = null;
    }

    /// <summary>
    /// Streams this map (merging any on-disk backing with in-memory overlay entries) into a snapshot.
    /// </summary>
    /// <param name="writer">The target snapshot index writer.</param>
    /// <param name="codec">The compile-time generated key codec.</param>
    /// <returns>A pending handle adopted once the snapshot commits.</returns>
    public DiskIndexPendingHandle WriteDiskSnapshot(IDiskIndexWriter writer, KeyCodec<TKey> codec)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(codec);

        bool overlayEmpty = _directCount == 0 &&
                            (_sparseMap is null || _sparseMap.Count == 0) &&
                            (_overriddenDiskKeys is null || _overriddenDiskKeys.Count == 0);
        if (overlayEmpty && _disk is not null)
        {
            return DiskIndexStore<TKey>.CopyUnchanged(writer, _disk);
        }

        List<DiskIndexStore<TKey>.OrderedEntry> overlaySorted = [];
        if (!overlayEmpty)
        {
            this.CollectSortedOverlay(overlaySorted);
        }

        HashSet<TKey>? overridden = _overriddenDiskKeys;
        Func<TKey, RowAddress, bool>? skip = overridden is { Count: > 0 }
            ? (k, _) => overridden.Contains(k)
            : null;
        return DiskIndexStore<TKey>.WriteMergedOrdered(
            writer,
            codec,
            comparison: null,
            _disk,
            overlaySorted,
            skip,
            nullAddresses: []);
    }

    /// <summary>
    /// Loads this map's upper-level directory from a snapshot stream and clears any in-memory overlay.
    /// </summary>
    /// <param name="reader">The snapshot directory reader.</param>
    /// <param name="blockReader">The block reader pointing at the snapshot file.</param>
    /// <param name="codec">The compile-time generated key codec.</param>
    public void LoadDiskSnapshot(IDiskIndexReader reader, IDiskBlockReader blockReader, KeyCodec<TKey> codec)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(blockReader);
        ArgumentNullException.ThrowIfNull(codec);

        this.Clear();
        _disk = DiskIndexStore<TKey>.ReadDirectory(reader, blockReader, codec, comparison: null, isHashMode: false);
    }

    /// <summary>
    /// Repoints this map at a freshly committed snapshot and clears the in-memory overlay.
    /// </summary>
    /// <param name="blockReader">The block reader pointing at the committed snapshot.</param>
    /// <param name="pending">The pending handle returned by <see cref="WriteDiskSnapshot"/>.</param>
    public void AdoptDiskSnapshot(IDiskBlockReader blockReader, DiskIndexPendingHandle pending)
    {
        ArgumentNullException.ThrowIfNull(blockReader);
        ArgumentNullException.ThrowIfNull(pending);

        this.ClearOverlay();
        _overriddenDiskKeys = null;
        _ = _disk?.EvictCachedBlocks();
        _disk = DiskIndexStore<TKey>.FromPending(blockReader, pending);
    }

    /// <summary>
    /// Verifies the checksum of every on-disk leaf block belonging to this map.
    /// </summary>
    public void VerifyDiskBlocks() => _disk?.VerifyAllBlocks();

    /// <summary>
    /// Drops all cached on-disk leaf blocks held by this map to reclaim memory.
    /// </summary>
    /// <returns>The number of cached leaf blocks evicted.</returns>
    public int EvictCachedDiskBlocks() => _disk?.EvictCachedBlocks() ?? 0;

    /// <summary>
    /// Finds the lowest and the highest key whose row is on a page. It visits every entry, so it is meant for reporting damage.
    /// </summary>
    /// <param name="pageId">The page.</param>
    /// <param name="lowest">Receives the lowest key.</param>
    /// <param name="highest">Receives the highest key.</param>
    /// <returns><see langword="false"/> if no readable entry points at the page.</returns>
    public bool TryGetKeyRangeOfPage(uint pageId, out TKey lowest, out TKey highest)
    {
        KeyRange range = new(pageId);
        this.ForEachOverlayEntry(range, static (r, key, address) => r.Add(key, address));
        _disk?.VisitReadableEntries((key, address) =>
        {
            if (_overriddenDiskKeys is null || !_overriddenDiskKeys.Contains(key))
            {
                range.Add(key, address);
            }
        });
        lowest = range.Lowest;
        highest = range.Highest;
        return range.HasKey;
    }

    private sealed class KeyRange(uint pageId)
    {
        public TKey Lowest { get; private set; } = default!;

        public TKey Highest { get; private set; } = default!;

        public bool HasKey { get; private set; }

        public void Add(TKey key, RowAddress address)
        {
            if (address.PageId != pageId)
            {
                return;
            }

            if (!this.HasKey || DiskIndexStore<TKey>.CompareKeys(key, this.Lowest) < 0)
            {
                this.Lowest = key;
            }

            if (!this.HasKey || DiskIndexStore<TKey>.CompareKeys(key, this.Highest) > 0)
            {
                this.Highest = key;
            }

            this.HasKey = true;
        }
    }

    private void ClearOverlay()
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
                }
            }
        }

        if (_pageCounts is not null)
        {
            Array.Clear(_pageCounts, 0, _windowPageCount);
        }

        _freePages?.Clear();
        _sparseMap = null;
        _basePageIndex = 0;
        _windowPageCount = 0;
        _allocatedPageCount = 0;
        _directCount = 0;
    }

    private void CollectSortedOverlay(List<DiskIndexStore<TKey>.OrderedEntry> destination)
    {
        this.ForEachOverlayEntry(destination, static (list, key, addr) =>
            list.Add(new DiskIndexStore<TKey>.OrderedEntry(key, addr)));

        if (_sparseMap is { Count: > 0 })
        {
            destination.Sort(static (a, b) => DiskIndexStore<TKey>.CompareKeys(a.Key, b.Key));
        }
    }

    internal void CollectHashOverlay(KeyCodec<TKey> codec, List<DiskIndexStore<TKey>.HashEntry> destination)
    {
        this.ForEachOverlayEntry((codec, destination), static (state, key, addr) =>
            state.destination.Add(new DiskIndexStore<TKey>.HashEntry(
                DiskIndexStore<TKey>.ComputeStableHash(state.codec, in key),
                key,
                addr)));
    }

    private void ForEachOverlayEntry<TState>(TState state, Action<TState, TKey, RowAddress> visitor)
    {
        if (_directCount > 0 && _pages is not null)
        {
            for (int rel = 0; rel < _windowPageCount; rel++)
            {
                RowAddress[]? page = _pages[rel];
                if (page is null)
                {
                    continue;
                }

                ulong baseKey = (ulong)(_basePageIndex + rel) << PageShift;
                for (int slot = 0; slot < PageSize; slot++)
                {
                    RowAddress addr = page[slot];
                    if (!addr.IsNull)
                    {
                        visitor(state, FromNonNegativeIndex(baseKey + (ulong)slot), addr);
                    }
                }
            }
        }

        if (_sparseMap is { Count: > 0 })
        {
            foreach (KeyValuePair<TKey, RowAddress> kvp in _sparseMap)
            {
                visitor(state, kvp.Key, kvp.Value);
            }
        }
    }

    private static TKey FromNonNegativeIndex(ulong index)
    {
        if (typeof(TKey) == typeof(ulong))
        {
            return Unsafe.As<ulong, TKey>(ref index);
        }

        if (typeof(TKey) == typeof(long))
        {
            long v = (long)index;
            return Unsafe.As<long, TKey>(ref v);
        }

        if (typeof(TKey) == typeof(uint))
        {
            uint v = (uint)index;
            return Unsafe.As<uint, TKey>(ref v);
        }

        if (typeof(TKey) == typeof(int))
        {
            int v = (int)index;
            return Unsafe.As<int, TKey>(ref v);
        }

        if (typeof(TKey) == typeof(ushort))
        {
            ushort v = (ushort)index;
            return Unsafe.As<ushort, TKey>(ref v);
        }

        if (typeof(TKey) == typeof(short))
        {
            short v = (short)index;
            return Unsafe.As<short, TKey>(ref v);
        }

        if (typeof(TKey) == typeof(byte))
        {
            byte v = (byte)index;
            return Unsafe.As<byte, TKey>(ref v);
        }

        sbyte s = (sbyte)index;
        return Unsafe.As<sbyte, TKey>(ref s);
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
