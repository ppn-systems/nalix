// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Inline 2-slot row-address bucket that promotes to a <see cref="HashSet{T}"/> only when 3 or more rows share the same key.
/// </summary>
internal struct AddressBucket
{
    private int _count;
    private RowAddress _first;
    private RowAddress _second;
    private HashSet<RowAddress>? _overflow;

    public readonly int Count => _count;

    public readonly bool IsEmpty => _count == 0;

    public readonly HashSet<RowAddress>? Overflow => _overflow;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly RowAddress GetInline(int index)
        => index == 0 ? _first : _second;

    public void Add(RowAddress address)
    {
        if (_overflow is not null)
        {
            if (_overflow.Add(address))
            {
                _count = _overflow.Count;
            }

            return;
        }

        if (_count == 0)
        {
            _first = address;
            _count = 1;
            return;
        }

        if (_count == 1)
        {
            if (_first == address)
            {
                return;
            }

            _second = address;
            _count = 2;
            return;
        }

        if (_first == address || _second == address)
        {
            return;
        }

        HashSet<RowAddress> set = new(4)
        {
            _first,
            _second,
            address
        };

        _first = RowAddress.Null;
        _second = RowAddress.Null;
        _overflow = set;
        _count = set.Count;
    }

    public bool Remove(RowAddress address)
    {
        if (_overflow is not null)
        {
            if (!_overflow.Remove(address))
            {
                return false;
            }

            _count = _overflow.Count;
            return true;
        }

        if (_count == 0)
        {
            return false;
        }

        if (_count == 1)
        {
            if (_first != address)
            {
                return false;
            }

            _first = RowAddress.Null;
            _count = 0;
            return true;
        }

        if (_first == address)
        {
            _first = _second;
            _second = RowAddress.Null;
            _count = 1;
            return true;
        }

        if (_second == address)
        {
            _second = RowAddress.Null;
            _count = 1;
            return true;
        }

        return false;
    }

    public readonly int CopyTo(Span<RowAddress> destination)
    {
        if (destination.IsEmpty || _count == 0)
        {
            return 0;
        }

        if (_overflow is null)
        {
            int copied = 0;
            if (_count >= 1)
            {
                destination[copied++] = _first;
            }

            if (_count >= 2 && copied < destination.Length)
            {
                destination[copied++] = _second;
            }

            return copied;
        }

        int written = 0;
        foreach (RowAddress addr in _overflow)
        {
            if (written >= destination.Length)
            {
                break;
            }

            destination[written++] = addr;
        }

        return written;
    }
}
