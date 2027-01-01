// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Zero-allocation stack cursor iterating matching <see cref="RowAddress"/> values for a point index lookup.
/// </summary>
public ref struct IndexAddressCursor
{
    private readonly int _inlineCount;
    private readonly RowAddress _first;
    private readonly RowAddress _second;
    private readonly bool _hasOverflow;
    private readonly IDiskAddressStream? _diskStream;
    private HashSet<RowAddress>.Enumerator _overflowEnumerator;
    private int _inlineIndex;

    internal IndexAddressCursor(in AddressBucket bucket, IDiskAddressStream? diskStream = null)
    {
        _diskStream = diskStream;
        if (bucket.Overflow is { } set)
        {
            _inlineCount = 0;
            _first = RowAddress.Null;
            _second = RowAddress.Null;
            _hasOverflow = true;
            _overflowEnumerator = set.GetEnumerator();
            _inlineIndex = 0;
        }
        else
        {
            _inlineCount = bucket.Count;
            _first = _inlineCount >= 1 ? bucket.GetInline(0) : RowAddress.Null;
            _second = _inlineCount >= 2 ? bucket.GetInline(1) : RowAddress.Null;
            _hasOverflow = false;
            _overflowEnumerator = default;
            _inlineIndex = 0;
        }
    }

    internal IndexAddressCursor(RowAddress singleAddress, IDiskAddressStream? diskStream = null)
    {
        _inlineCount = 1;
        _first = singleAddress;
        _second = RowAddress.Null;
        _hasOverflow = false;
        _diskStream = diskStream;
        _overflowEnumerator = default;
        _inlineIndex = 0;
    }

    internal IndexAddressCursor(IDiskAddressStream diskStream)
    {
        _inlineCount = 0;
        _first = RowAddress.Null;
        _second = RowAddress.Null;
        _hasOverflow = false;
        _diskStream = diskStream;
        _overflowEnumerator = default;
        _inlineIndex = 0;
    }

    /// <summary>
    /// Advances the cursor and returns the next matching <see cref="RowAddress"/>.
    /// </summary>
    /// <param name="address">Receives the next matching row address.</param>
    /// <returns><see langword="true"/> if an address was yielded; otherwise, <see langword="false"/>.</returns>
    public bool TryGetNext(out RowAddress address)
    {
        if (_hasOverflow)
        {
            if (_overflowEnumerator.MoveNext())
            {
                address = _overflowEnumerator.Current;
                return true;
            }
        }
        else if (_inlineIndex < _inlineCount)
        {
            address = _inlineIndex == 0 ? _first : _second;
            _inlineIndex++;
            return true;
        }

        if (_diskStream is not null && _diskStream.TryGetNext(out address))
        {
            return true;
        }

        address = RowAddress.Null;
        return false;
    }
}
