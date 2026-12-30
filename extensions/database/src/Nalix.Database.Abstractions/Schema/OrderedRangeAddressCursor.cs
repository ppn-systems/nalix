// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Zero-allocation stack cursor iterating sorted <see cref="RowAddress"/> values across a key range.
/// </summary>
/// <typeparam name="TColumn">The ordered key type.</typeparam>
public ref struct OrderedRangeAddressCursor<TColumn>
{
    private readonly List<OrderedLeafBlock<TColumn>>? _leaves;
    private readonly TColumn _maxValue;
    private readonly bool _includeMax;
    private readonly Comparison<TColumn>? _customComparison;
    private OrderedLeafBlock<TColumn>? _currentLeaf;
    private bool _currentLeafWithinMax;
    private int _leafIndex;
    private int _entryIndex;
    private IndexAddressCursor _bucketCursor;
    private bool _hasActiveBucket;

    internal OrderedRangeAddressCursor(
        List<OrderedLeafBlock<TColumn>> leaves,
        int startLeafIndex,
        int startEntryIndex,
        TColumn maxValue,
        bool includeMax,
        Comparison<TColumn>? customComparison)
    {
        _leaves = leaves;
        _leafIndex = startLeafIndex;
        _entryIndex = startEntryIndex;
        _maxValue = maxValue;
        _includeMax = includeMax;
        _customComparison = customComparison;
        _currentLeaf = startLeafIndex < leaves.Count ? leaves[startLeafIndex] : null;
        _currentLeafWithinMax = false;
        _bucketCursor = default;
        _hasActiveBucket = false;

        if (_currentLeaf is not null)
        {
            int maxCmp = OrderedTableIndex<byte, TColumn>.CompareKeys(_currentLeaf.MaxKey, _maxValue, _customComparison);
            _currentLeafWithinMax = maxCmp < 0 || (maxCmp == 0 && _includeMax);
        }
    }

    /// <summary>
    /// Advances the range cursor and returns the next matching <see cref="RowAddress"/>.
    /// </summary>
    /// <param name="address">Receives the next matching row address.</param>
    /// <returns><see langword="true"/> if an address was yielded; otherwise, <see langword="false"/>.</returns>
    public bool TryGetNext(out RowAddress address)
    {
        if (_leaves is null)
        {
            address = RowAddress.Null;
            return false;
        }

        while (true)
        {
            if (_hasActiveBucket)
            {
                if (_bucketCursor.TryGetNext(out address))
                {
                    return true;
                }

                _hasActiveBucket = false;
                _entryIndex++;
            }

            if (_currentLeaf is null)
            {
                address = RowAddress.Null;
                return false;
            }

            if (_entryIndex >= _currentLeaf.Count)
            {
                _leafIndex++;
                _entryIndex = 0;
                if (_leafIndex >= _leaves.Count)
                {
                    _currentLeaf = null;
                    address = RowAddress.Null;
                    return false;
                }

                _currentLeaf = _leaves[_leafIndex];
                int maxCmp = OrderedTableIndex<byte, TColumn>.CompareKeys(_currentLeaf.MaxKey, _maxValue, _customComparison);
                _currentLeafWithinMax = maxCmp < 0 || (maxCmp == 0 && _includeMax);
                continue;
            }

            if (!_currentLeafWithinMax)
            {
                int cmp = OrderedTableIndex<byte, TColumn>.CompareKeys(_currentLeaf.Keys[_entryIndex], _maxValue, _customComparison);
                if (cmp > 0 || (cmp == 0 && !_includeMax))
                {
                    _leafIndex = _leaves.Count;
                    _currentLeaf = null;
                    address = RowAddress.Null;
                    return false;
                }
            }

            ref AddressBucket bucket = ref _currentLeaf.Buckets[_entryIndex];
            if (bucket.Overflow is null && bucket.Count == 1)
            {
                address = bucket.GetInline(0);
                _entryIndex++;
                return true;
            }

            _bucketCursor = new IndexAddressCursor(in bucket);
            _hasActiveBucket = true;
        }
    }
}
