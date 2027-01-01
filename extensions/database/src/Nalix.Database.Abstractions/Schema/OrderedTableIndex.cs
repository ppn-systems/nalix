// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Maintains a sorted, zero-boxing 2-level leaf-block secondary or unique index supporting range scans and Top-K queries.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
/// <typeparam name="TColumn">The comparable indexed column or composite tuple type.</typeparam>
public sealed partial class OrderedTableIndex<TRow, TColumn> : ITypedTableIndex<TRow, TColumn>
    where TRow : struct
{
    private const int MaxPooledLeaves = 8;

    private readonly ColumnValueSelector<TRow, TColumn> _selector;
    private readonly Comparison<TColumn>? _customComparison;
    private readonly KeyCodec<TColumn>? _keyCodec;
    private readonly bool _isUnique;
    private readonly List<OrderedLeafBlock<TColumn>> _leaves = [];
    private readonly Stack<OrderedLeafBlock<TColumn>> _freeLeaves = new(4);
    private DiskIndexStore<TColumn>? _disk;
    private HashSet<RowAddress>? _removedAddresses;
    private bool _hasNullUnique;
    private RowAddress _nullUniqueAddress;
    private AddressBucket _nullBucket;

    /// <inheritdoc/>
    public IndexSchema Schema { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="OrderedTableIndex{TRow, TColumn}"/> class.
    /// </summary>
    /// <param name="schema">The index schema metadata.</param>
    /// <param name="selector">The zero-allocation column value selector.</param>
    /// <param name="customComparison">Optional custom comparison delegate (for example ordinal string tuple comparisons).</param>
    /// <param name="keyCodec">Optional compile-time generated key codec enabling on-disk snapshot storage.</param>
    public OrderedTableIndex(
        IndexSchema schema,
        ColumnValueSelector<TRow, TColumn> selector,
        Comparison<TColumn>? customComparison = null,
        KeyCodec<TColumn>? keyCodec = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(selector);

        this.Schema = schema;
        _selector = selector;
        _customComparison = customComparison;
        _keyCodec = keyCodec;
        _isUnique = schema.IsUnique;
    }

    /// <inheritdoc/>
    public void ValidateInsert(in TRow row)
    {
        if (!_isUnique)
        {
            return;
        }

        TColumn value = _selector(in row);
        if (this.ContainsUnique(value))
        {
            throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
        }
    }

    /// <inheritdoc/>
    public void ValidateUpdate(in TRow oldRow, in TRow newRow)
    {
        if (!_isUnique)
        {
            return;
        }

        TColumn oldValue = _selector(in oldRow);
        TColumn newValue = _selector(in newRow);
        if (this.AreKeysEqual(oldValue, newValue))
        {
            return;
        }

        if (this.ContainsUnique(newValue))
        {
            throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
        }
    }

    /// <inheritdoc/>
    public void Insert(RowAddress address, in TRow row)
        => this.InsertValue(address, _selector(in row));

    /// <inheritdoc/>
    public void Update(RowAddress address, in TRow oldRow, in TRow newRow)
    {
        TColumn oldValue = _selector(in oldRow);
        TColumn newValue = _selector(in newRow);
        if (this.AreKeysEqual(oldValue, newValue))
        {
            return;
        }

        if (oldValue is not null &&
            newValue is not null &&
            this.TryLocateKey(oldValue, out int leafIdx, out int entryIdx))
        {
            OrderedLeafBlock<TColumn> leaf = _leaves[leafIdx];
            ref AddressBucket bucket = ref leaf.Buckets[entryIdx];
            if (bucket.Overflow is null &&
                bucket.Count == 1 &&
                bucket.GetInline(0) == address &&
                this.IsStrictlyBetweenNeighbors(leafIdx, entryIdx, newValue))
            {
                if (_isUnique &&
                    _disk is not null &&
                    _disk.TryFindOrderedUnique(newValue, out RowAddress existingDisk) &&
                    (_removedAddresses is null || !_removedAddresses.Contains(existingDisk)))
                {
                    throw new DuplicateKeyException(
                        $"Duplicate value '{newValue}' violates unique index '{this.Schema.Name}'.");
                }

                leaf.Keys[entryIdx] = newValue;
                return;
            }
        }

        this.RemoveValue(address, oldValue);
        this.InsertValue(address, newValue);
    }

    /// <inheritdoc/>
    public void Remove(RowAddress address, in TRow row)
        => this.RemoveValue(address, _selector(in row));

    /// <inheritdoc/>
    public long EstimateResidentBytes()
    {
        // Every leaf owns a fixed-capacity key array and bucket array regardless of how full it is.
        long leafBytes = 32L + (2L * 24L) +
                         ((long)OrderedLeafBlock<TColumn>.Capacity * (Unsafe.SizeOf<TColumn>() + Unsafe.SizeOf<AddressBucket>()));
        long bytes = (_leaves.Count + _freeLeaves.Count) * leafBytes;
        for (int i = 0; i < _leaves.Count; i++)
        {
            OrderedLeafBlock<TColumn> leaf = _leaves[i];
            for (int e = 0; e < leaf.Count; e++)
            {
                bytes += IndexMemoryEstimate.KeyPayload(leaf.Keys[e]);
                bytes += IndexMemoryEstimate.BucketOverflow(in leaf.Buckets[e]);
            }
        }

        if (_removedAddresses is { Count: > 0 })
        {
            bytes += IndexMemoryEstimate.HashSet(_removedAddresses.Count, Unsafe.SizeOf<RowAddress>());
        }

        if (_disk is not null)
        {
            bytes += _disk.EstimateResidentBytes();
        }

        return bytes + IndexMemoryEstimate.BucketOverflow(in _nullBucket);
    }

    /// <inheritdoc/>
    public void Clear()
    {
        this.ClearOverlay(releaseBuffers: true);
        _ = _disk?.EvictCachedBlocks();
        _disk = null;
        _removedAddresses = null;
    }

    /// <inheritdoc/>
    public bool TryFindUnique(TColumn value, out RowAddress address)
    {
        if (!_isUnique)
        {
            throw new InvalidOperationException($"Index '{this.Schema.Name}' is not unique.");
        }

        if (value is null)
        {
            if (_hasNullUnique)
            {
                address = _nullUniqueAddress;
                return true;
            }

            if (_disk is not null && _disk.TryFindNullUnique(_removedAddresses, out address))
            {
                return true;
            }

            address = default;
            return false;
        }

        if (this.TryLocateKey(value, out int leafIdx, out int entryIdx))
        {
            address = _leaves[leafIdx].Buckets[entryIdx].GetInline(0);
            return true;
        }

        if (_disk is not null &&
            _disk.TryFindOrderedUnique(value, out RowAddress diskAddr) &&
            (_removedAddresses is null || !_removedAddresses.Contains(diskAddr)))
        {
            address = diskAddr;
            return true;
        }

        address = default;
        return false;
    }

    /// <inheritdoc/>
    public int CopyMatches(TColumn value, Span<RowAddress> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (_isUnique)
        {
            if (this.TryFindUnique(value, out RowAddress single))
            {
                destination[0] = single;
                return 1;
            }

            return 0;
        }

        int copied = 0;
        if (value is null)
        {
            copied += _nullBucket.CopyTo(destination);
            if (_disk is not null && copied < destination.Length)
            {
                copied += _disk.CopyNulls(_removedAddresses, destination[copied..]);
            }

            return copied;
        }

        if (this.TryLocateKey(value, out int leafIdx, out int entryIdx))
        {
            copied += _leaves[leafIdx].Buckets[entryIdx].CopyTo(destination);
        }

        if (_disk is not null && copied < destination.Length)
        {
            IDiskAddressStream? stream = _disk.OpenOrderedPointStream(value, _removedAddresses);
            if (stream is not null)
            {
                while (copied < destination.Length && stream.TryGetNext(out RowAddress addr))
                {
                    destination[copied++] = addr;
                }
            }
        }

        return copied;
    }

    /// <inheritdoc/>
    public IndexAddressCursor Seek(TColumn value)
    {
        if (_isUnique)
        {
            return this.TryFindUnique(value, out RowAddress single)
                ? new IndexAddressCursor(single)
                : default;
        }

        if (value is null)
        {
            IDiskAddressStream? nullStream = _disk?.OpenNullStream(_removedAddresses);
            if (_nullBucket.IsEmpty)
            {
                return nullStream is null ? default : new IndexAddressCursor(nullStream);
            }

            return new IndexAddressCursor(in _nullBucket, nullStream);
        }

        IDiskAddressStream? diskStream = _disk?.OpenOrderedPointStream(value, _removedAddresses);
        if (!this.TryLocateKey(value, out int leafIdx, out int entryIdx))
        {
            return diskStream is null ? default : new IndexAddressCursor(diskStream);
        }

        return new IndexAddressCursor(in _leaves[leafIdx].Buckets[entryIdx], diskStream);
    }

    /// <summary>
    /// Opens a zero-allocation cursor over all row addresses whose keys fall inside the specified range.
    /// </summary>
    /// <param name="minValue">The lower bound key.</param>
    /// <param name="maxValue">The upper bound key.</param>
    /// <param name="includeMin">Whether <paramref name="minValue"/> is inclusive.</param>
    /// <param name="includeMax">Whether <paramref name="maxValue"/> is inclusive.</param>
    /// <returns>An <see cref="OrderedRangeAddressCursor{TColumn}"/> yielding matching addresses in ascending key order.</returns>
    public OrderedRangeAddressCursor<TColumn> SeekRange(
        TColumn minValue,
        TColumn maxValue,
        bool includeMin = true,
        bool includeMax = true)
    {
        if (minValue is null || maxValue is null || (_leaves.Count == 0 && _disk is null))
        {
            return default;
        }

        int boundCmp = CompareKeys(minValue, maxValue, _customComparison);
        if (boundCmp > 0 || (boundCmp == 0 && (!includeMin || !includeMax)))
        {
            return default;
        }

        IOrderedDiskAddressStream<TColumn>? diskStream = _disk?.OpenOrderedRangeStream(
            minValue,
            maxValue,
            includeMin,
            includeMax,
            _removedAddresses);

        int leafIdx = _leaves.Count;
        int entryIdx = 0;
        if (_leaves.Count > 0)
        {
            leafIdx = this.FindLeafLowerBound(minValue);
            if (leafIdx < _leaves.Count)
            {
                OrderedLeafBlock<TColumn> leaf = _leaves[leafIdx];
                entryIdx = this.BinarySearchLeaf(leaf, minValue);
                if (entryIdx < 0)
                {
                    entryIdx = ~entryIdx;
                }
                else if (!includeMin)
                {
                    entryIdx++;
                }

                if (entryIdx >= leaf.Count)
                {
                    leafIdx++;
                    entryIdx = 0;
                }
            }
        }

        bool hasMem = leafIdx < _leaves.Count;
        if (!hasMem && diskStream is null)
        {
            return default;
        }

        return new OrderedRangeAddressCursor<TColumn>(
            hasMem ? _leaves : null,
            leafIdx,
            entryIdx,
            maxValue,
            includeMax,
            _customComparison,
            diskStream);
    }

    /// <summary>
    /// Copies up to <paramref name="destination"/> length row addresses ordered by key ascending or descending.
    /// </summary>
    /// <param name="destination">The destination span.</param>
    /// <param name="descending">Whether to return highest keys first (<see langword="true"/>) or lowest keys first.</param>
    /// <returns>The number of row addresses copied.</returns>
    public int CopyTop(Span<RowAddress> destination, bool descending = true)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (_disk is not null)
        {
            return this.CopyTopWithDisk(destination, descending);
        }

        int copied = 0;
        if (descending)
        {
            for (int l = _leaves.Count - 1; l >= 0 && copied < destination.Length; l--)
            {
                OrderedLeafBlock<TColumn> leaf = _leaves[l];
                for (int e = leaf.Count - 1; e >= 0 && copied < destination.Length; e--)
                {
                    copied += leaf.Buckets[e].CopyTo(destination[copied..]);
                }
            }

            if (copied < destination.Length)
            {
                copied += this.CopyNullEntries(destination[copied..]);
            }
        }
        else
        {
            copied += this.CopyNullEntries(destination);

            for (int l = 0; l < _leaves.Count && copied < destination.Length; l++)
            {
                OrderedLeafBlock<TColumn> leaf = _leaves[l];
                for (int e = 0; e < leaf.Count && copied < destination.Length; e++)
                {
                    copied += leaf.Buckets[e].CopyTo(destination[copied..]);
                }
            }
        }

        return copied;
    }

    private int CopyNullEntries(Span<RowAddress> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        if (_isUnique)
        {
            if (_hasNullUnique)
            {
                destination[0] = _nullUniqueAddress;
                return 1;
            }

            return 0;
        }

        return _nullBucket.IsEmpty ? 0 : _nullBucket.CopyTo(destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int CompareKeys(TColumn x, TColumn y, Comparison<TColumn>? customComparison)
    {
        if (customComparison is not null)
        {
            return customComparison(x, y);
        }

        if (typeof(TColumn) == typeof(string))
        {
            return string.CompareOrdinal(
                Unsafe.As<TColumn, string>(ref x),
                Unsafe.As<TColumn, string>(ref y));
        }

        return Comparer<TColumn>.Default.Compare(x, y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AreKeysEqual(TColumn x, TColumn y)
    {
        if (x is null || y is null)
        {
            return x is null && y is null;
        }

        return CompareKeys(x, y, _customComparison) == 0;
    }

    private bool IsStrictlyBetweenNeighbors(int leafIdx, int entryIdx, TColumn newValue)
    {
        OrderedLeafBlock<TColumn> leaf = _leaves[leafIdx];
        if (entryIdx > 0)
        {
            if (CompareKeys(leaf.Keys[entryIdx - 1], newValue, _customComparison) >= 0)
            {
                return false;
            }
        }
        else if (leafIdx > 0)
        {
            if (CompareKeys(_leaves[leafIdx - 1].MaxKey, newValue, _customComparison) >= 0)
            {
                return false;
            }
        }

        if (entryIdx + 1 < leaf.Count)
        {
            if (CompareKeys(newValue, leaf.Keys[entryIdx + 1], _customComparison) >= 0)
            {
                return false;
            }
        }
        else if (leafIdx + 1 < _leaves.Count)
        {
            if (CompareKeys(newValue, _leaves[leafIdx + 1].Keys[0], _customComparison) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    private bool ContainsUnique(TColumn value)
        => this.TryFindUnique(value, out _);

    private void InsertValue(RowAddress address, TColumn value)
    {
        if (_isUnique && this.ContainsUnique(value))
        {
            throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
        }

        if (value is null)
        {
            if (_isUnique)
            {
                _hasNullUnique = true;
                _nullUniqueAddress = address;
                return;
            }

            _nullBucket.Add(address);
            return;
        }

        if (_leaves.Count == 0)
        {
            OrderedLeafBlock<TColumn> firstLeaf = this.RentLeaf();
            firstLeaf.Keys[0] = value;
            firstLeaf.Buckets[0].Add(address);
            firstLeaf.Count = 1;
            _leaves.Add(firstLeaf);
            return;
        }

        int leafIdx = this.FindLeafForInsert(value);
        OrderedLeafBlock<TColumn> leaf = _leaves[leafIdx];
        int pos = this.BinarySearchLeaf(leaf, value);

        if (pos >= 0)
        {
            leaf.Buckets[pos].Add(address);
            return;
        }

        int insertAt = ~pos;
        if (leaf.Count == OrderedLeafBlock<TColumn>.Capacity)
        {
            OrderedLeafBlock<TColumn> right = this.RentLeaf();
            const int half = OrderedLeafBlock<TColumn>.Capacity / 2;
            Array.Copy(leaf.Keys, half, right.Keys, 0, half);
            Array.Copy(leaf.Buckets, half, right.Buckets, 0, half);
            Array.Clear(leaf.Keys, half, half);
            Array.Clear(leaf.Buckets, half, half);
            leaf.Count = half;
            right.Count = half;
            _leaves.Insert(leafIdx + 1, right);

            if (insertAt > half)
            {
                leaf = right;
                insertAt -= half;
            }
        }

        if (insertAt < leaf.Count)
        {
            Array.Copy(leaf.Keys, insertAt, leaf.Keys, insertAt + 1, leaf.Count - insertAt);
            Array.Copy(leaf.Buckets, insertAt, leaf.Buckets, insertAt + 1, leaf.Count - insertAt);
        }

        leaf.Keys[insertAt] = value;
        leaf.Buckets[insertAt] = default;
        leaf.Buckets[insertAt].Add(address);
        leaf.Count++;
    }

    private void RemoveValue(RowAddress address, TColumn value)
    {
        bool removedFromOverlay = false;
        if (value is null)
        {
            if (_isUnique)
            {
                if (_hasNullUnique && _nullUniqueAddress == address)
                {
                    _hasNullUnique = false;
                    _nullUniqueAddress = default;
                    removedFromOverlay = true;
                }
            }
            else
            {
                removedFromOverlay = _nullBucket.Remove(address);
            }
        }
        else if (this.TryLocateKey(value, out int leafIdx, out int entryIdx))
        {
            OrderedLeafBlock<TColumn> leaf = _leaves[leafIdx];
            if (_isUnique)
            {
                if (leaf.Buckets[entryIdx].GetInline(0) == address)
                {
                    removedFromOverlay = true;
                    this.RemoveLeafEntry(leafIdx, entryIdx);
                }
            }
            else if (leaf.Buckets[entryIdx].Remove(address))
            {
                removedFromOverlay = true;
                if (leaf.Buckets[entryIdx].IsEmpty)
                {
                    this.RemoveLeafEntry(leafIdx, entryIdx);
                }
            }
        }

        if (!removedFromOverlay && _disk is not null)
        {
            _removedAddresses ??= [];
            _ = _removedAddresses.Add(address);
        }
    }

    private void RemoveLeafEntry(int leafIdx, int entryIdx)
    {
        OrderedLeafBlock<TColumn> leaf = _leaves[leafIdx];
        int tail = leaf.Count - entryIdx - 1;
        if (tail > 0)
        {
            Array.Copy(leaf.Keys, entryIdx + 1, leaf.Keys, entryIdx, tail);
            Array.Copy(leaf.Buckets, entryIdx + 1, leaf.Buckets, entryIdx, tail);
        }

        leaf.Count--;
        leaf.Keys[leaf.Count] = default!;
        leaf.Buckets[leaf.Count] = default;

        if (leaf.Count == 0)
        {
            _leaves.RemoveAt(leafIdx);
            this.ReturnLeaf(leaf);
        }
    }

    private OrderedLeafBlock<TColumn> RentLeaf()
        => _freeLeaves.Count > 0 ? _freeLeaves.Pop() : new OrderedLeafBlock<TColumn>();

    private void ReturnLeaf(OrderedLeafBlock<TColumn> leaf)
    {
        if (_freeLeaves.Count < MaxPooledLeaves)
        {
            _freeLeaves.Push(leaf);
        }
    }

    private bool TryLocateKey(TColumn value, out int leafIndex, out int entryIndex)
    {
        if (_leaves.Count == 0)
        {
            leafIndex = -1;
            entryIndex = -1;
            return false;
        }

        leafIndex = this.FindLeafLowerBound(value);
        if (leafIndex >= _leaves.Count)
        {
            entryIndex = -1;
            return false;
        }

        entryIndex = this.BinarySearchLeaf(_leaves[leafIndex], value);
        return entryIndex >= 0;
    }

    private int FindLeafLowerBound(TColumn value)
    {
        int lo = 0;
        int hi = _leaves.Count - 1;
        int ans = _leaves.Count;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (CompareKeys(_leaves[mid].MaxKey, value, _customComparison) >= 0)
            {
                ans = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return ans;
    }

    private int FindLeafForInsert(TColumn value)
    {
        int idx = this.FindLeafLowerBound(value);
        return idx >= _leaves.Count ? _leaves.Count - 1 : idx;
    }

    private int BinarySearchLeaf(OrderedLeafBlock<TColumn> leaf, TColumn value)
    {
        int lo = 0;
        int hi = leaf.Count - 1;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = CompareKeys(leaf.Keys[mid], value, _customComparison);
            if (cmp == 0)
            {
                return mid;
            }

            if (cmp < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return ~lo;
    }
}
