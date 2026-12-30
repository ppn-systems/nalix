// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Hybrid <c>O(1)</c> primary key map using a 2-level direct paged array for dense non-negative integer keys (<c>&lt; 16M</c>)
/// and falling back cleanly to a <see cref="Dictionary{TKey, TValue}"/> for sparse, negative, or non-integer keys.
/// </summary>
/// <typeparam name="TKey">The primary key type.</typeparam>
internal sealed class PrimaryKeyMap<TKey>
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
{
    private const int PageShift = 10;
    private const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;
    private const ulong MaxDirectKey = 16_777_216UL;

    private static readonly bool s_supportsDirect =
        typeof(TKey) == typeof(byte) ||
        typeof(TKey) == typeof(ushort) ||
        typeof(TKey) == typeof(short) ||
        typeof(TKey) == typeof(uint) ||
        typeof(TKey) == typeof(int) ||
        typeof(TKey) == typeof(ulong) ||
        typeof(TKey) == typeof(long);

    private RowAddress[]?[]? _pages;
    private int _directCount;
    private Dictionary<TKey, RowAddress>? _sparseMap;

    public int Count => _directCount + (_sparseMap?.Count ?? 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(TKey key, out RowAddress address)
    {
        if (s_supportsDirect && TryToDirectIndex(key, out ulong index))
        {
            RowAddress[]?[]? pages = _pages;
            if (pages is not null)
            {
                int pageIdx = (int)(index >> PageShift);
                if ((uint)pageIdx < (uint)pages.Length)
                {
                    RowAddress[]? page = pages[pageIdx];
                    if (page is not null)
                    {
                        address = page[(int)(index & PageMask)];
                        return !address.IsNull;
                    }
                }
            }

            address = RowAddress.Null;
            return false;
        }

        if (_sparseMap is not null)
        {
            return _sparseMap.TryGetValue(key, out address);
        }

        address = RowAddress.Null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ContainsKey(TKey key)
        => this.TryGetValue(key, out _);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(TKey key, RowAddress address)
    {
        if (s_supportsDirect && TryToDirectIndex(key, out ulong index))
        {
            int pageIdx = (int)(index >> PageShift);
            RowAddress[]?[] pages = this.EnsureOuterCapacity(pageIdx);
            RowAddress[]? page = pages[pageIdx];
            if (page is null)
            {
                page = new RowAddress[PageSize];
                pages[pageIdx] = page;
            }

            int slot = (int)(index & PageMask);
            if (!page[slot].IsNull)
            {
                return false;
            }

            page[slot] = address;
            _directCount++;
            return true;
        }

        _sparseMap ??= new Dictionary<TKey, RowAddress>();
        return _sparseMap.TryAdd(key, address);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Remove(TKey key)
    {
        if (s_supportsDirect && TryToDirectIndex(key, out ulong index))
        {
            RowAddress[]?[]? pages = _pages;
            if (pages is null)
            {
                return false;
            }

            int pageIdx = (int)(index >> PageShift);
            if ((uint)pageIdx >= (uint)pages.Length)
            {
                return false;
            }

            RowAddress[]? page = pages[pageIdx];
            if (page is null)
            {
                return false;
            }

            int slot = (int)(index & PageMask);
            if (page[slot].IsNull)
            {
                return false;
            }

            page[slot] = RowAddress.Null;
            _directCount--;
            return true;
        }

        return _sparseMap is not null && _sparseMap.Remove(key);
    }

    public void Clear()
    {
        if (_pages is not null)
        {
            Array.Clear(_pages);
        }

        _directCount = 0;
        _sparseMap?.Clear();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private RowAddress[]?[] EnsureOuterCapacity(int pageIdx)
    {
        if (_pages is null)
        {
            int initial = Math.Max(4, pageIdx + 1);
            _pages = new RowAddress[initial][];
            return _pages;
        }

        if ((uint)pageIdx >= (uint)_pages.Length)
        {
            int newSize = Math.Max(pageIdx + 1, _pages.Length * 2);
            Array.Resize(ref _pages, newSize);
        }

        return _pages;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryToDirectIndex(TKey key, out ulong index)
    {
        if (typeof(TKey) == typeof(ulong))
        {
            ulong u64 = Unsafe.As<TKey, ulong>(ref key);
            if (u64 < MaxDirectKey)
            {
                index = u64;
                return true;
            }

            index = 0UL;
            return false;
        }

        if (typeof(TKey) == typeof(long))
        {
            long i64 = Unsafe.As<TKey, long>(ref key);
            if ((ulong)i64 < MaxDirectKey)
            {
                index = (ulong)i64;
                return true;
            }

            index = 0UL;
            return false;
        }

        if (typeof(TKey) == typeof(uint))
        {
            uint u32 = Unsafe.As<TKey, uint>(ref key);
            if (u32 < MaxDirectKey)
            {
                index = u32;
                return true;
            }

            index = 0UL;
            return false;
        }

        if (typeof(TKey) == typeof(int))
        {
            int i32 = Unsafe.As<TKey, int>(ref key);
            if ((uint)i32 < MaxDirectKey)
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

        index = 0UL;
        return false;
    }
}
