// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Nalix.Codec.Extensions;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Immutable on-disk sorted leaf-block index (ordered or hash-sorted) backed by snapshot blocks,
/// keeping only the upper-level fence array and a bounded thread-safe LRU cache of decoded leaves in RAM.
/// </summary>
/// <typeparam name="TKey">The indexed key type.</typeparam>
internal sealed partial class DiskIndexStore<TKey>
{
    private const uint LeafMagic = 0x5844494EU; // "NIDX"
    private const int LeafHeaderSize = 16;
    private const int MaxEntriesPerLeaf = 256;
    private const int TargetLeafRawBytes = 8192;
    private const int MaxLz4InputBytes = 256 * 1024;
    private const int MinCacheBudgetBytes = 65_536;

    private readonly IDiskBlockReader _blockReader;
    private readonly KeyCodec<TKey> _codec;
    private readonly Comparison<TKey>? _comparison;
    private readonly IEqualityComparer<TKey>? _comparer;
    private readonly bool _isHashMode;
    private readonly LeafMeta[] _metas;
    private readonly TKey[]? _maxKeys;
    private readonly uint[]? _maxHashes;
    private readonly RowAddress[] _nullAddresses;
    private readonly int _entryCount;
    private readonly long _directoryBytes;

    private readonly Lock _cacheGate = new();
    private readonly Dictionary<int, LinkedListNode<CacheEntry>> _cacheMap = [];
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _cachedBytes;

    private DiskIndexStore(
        IDiskBlockReader blockReader,
        KeyCodec<TKey> codec,
        Comparison<TKey>? comparison,
        IEqualityComparer<TKey>? comparer,
        bool isHashMode,
        LeafMeta[] metas,
        TKey[]? maxKeys,
        uint[]? maxHashes,
        RowAddress[] nullAddresses,
        int entryCount)
    {
        _blockReader = blockReader;
        _codec = codec;
        _comparison = comparison;
        _comparer = comparer;
        _isHashMode = isHashMode;
        _metas = metas;
        _maxKeys = maxKeys;
        _maxHashes = maxHashes;
        _nullAddresses = nullAddresses;
        _entryCount = entryCount;
        _directoryBytes = ComputeDirectoryBytes(codec, metas, maxKeys, maxHashes, nullAddresses);
    }

    public int EntryCount => _entryCount;

    public long EstimateResidentBytes()
        => _directoryBytes + Volatile.Read(ref _cachedBytes);

    /// <summary>
    /// Verifies the checksum of every leaf block without keeping any decoded leaf in RAM.
    /// </summary>
    public void VerifyAllBlocks()
    {
        for (int i = 0; i < _metas.Length; i++)
        {
            LeafMeta meta = _metas[i];
            _blockReader.VerifyBlock(meta.Offset, meta.Length, meta.Hash);
        }
    }

    /// <summary>
    /// Drops all cached leaf blocks and releases their accounted cache bytes.
    /// </summary>
    /// <summary>
    /// Visits every entry without the cache and passes over damaged leaves.
    /// </summary>
    public void VisitReadableEntries(Action<TKey, RowAddress> visitor)
    {
        for (int i = 0; i < _metas.Length; i++)
        {
            LeafData leaf;
            try
            {
                leaf = this.LoadLeafUncached(i);
            }
            catch (DatabaseCorruptionException)
            {
                continue;
            }

            for (int e = 0; e < leaf.Count; e++)
            {
                visitor(leaf.Keys[e], leaf.Addresses[e]);
            }
        }
    }

    public int EvictCachedBlocks()
    {
        long freed;
        int evicted;
        lock (_cacheGate)
        {
            evicted = _cacheMap.Count;
            if (evicted == 0)
            {
                return 0;
            }

            freed = _cachedBytes;
            _cacheMap.Clear();
            _lru.Clear();
            Volatile.Write(ref _cachedBytes, 0L);
        }

        if (freed > 0L)
        {
            _blockReader.ReportCacheBytes(-freed);
        }

        return evicted;
    }

    /// <summary>
    /// Looks up a single unique key in an ordered (or primary-key) disk index.
    /// </summary>
    public bool TryFindOrderedUnique(TKey key, out RowAddress address)
    {
        if (_metas.Length == 0 || key is null)
        {
            address = RowAddress.Null;
            return false;
        }

        int leafIdx = this.FindOrderedLeafLowerBound(key);
        if (leafIdx >= _metas.Length)
        {
            address = RowAddress.Null;
            return false;
        }

        LeafData leaf = this.GetOrLoadLeaf(leafIdx);
        int pos = this.BinarySearchLeafLowerBound(leaf, key);
        if (pos < leaf.Count && this.CompareOrderedKeys(leaf.Keys[pos], key) == 0)
        {
            address = leaf.Addresses[pos];
            return true;
        }

        address = RowAddress.Null;
        return false;
    }

    /// <summary>
    /// Looks up a unique key in a hash-sorted disk index, ignoring addresses present in <paramref name="removed"/>.
    /// </summary>
    public bool TryFindHashUnique(TKey key, HashSet<RowAddress>? removed, out RowAddress address)
    {
        if (_metas.Length == 0 || key is null)
        {
            address = RowAddress.Null;
            return false;
        }

        uint targetHash = ComputeStableHash(_codec, in key);
        int leafIdx = this.FindHashLeafLowerBound(targetHash);
        while (leafIdx < _metas.Length)
        {
            LeafData leaf = this.GetOrLoadLeaf(leafIdx);
            int pos = BinarySearchHashLowerBound(leaf.Hashes!, leaf.Count, targetHash);
            for (int i = pos; i < leaf.Count; i++)
            {
                if (leaf.Hashes![i] != targetHash)
                {
                    address = RowAddress.Null;
                    return false;
                }

                RowAddress candidate = leaf.Addresses[i];
                if ((removed is null || !removed.Contains(candidate)) && this.KeysEqual(leaf.Keys[i], key))
                {
                    address = candidate;
                    return true;
                }
            }

            if (_maxHashes![leafIdx] > targetHash)
            {
                break;
            }

            leafIdx++;
        }

        address = RowAddress.Null;
        return false;
    }

    /// <summary>
    /// Opens a streaming cursor over all non-removed disk addresses matching <paramref name="key"/> in a hash-sorted index.
    /// </summary>
    public IDiskAddressStream? OpenHashPointStream(TKey key, HashSet<RowAddress>? removed)
    {
        if (_metas.Length == 0 || key is null)
        {
            return null;
        }

        uint targetHash = ComputeStableHash(_codec, in key);
        int leafIdx = this.FindHashLeafLowerBound(targetHash);
        return leafIdx >= _metas.Length
            ? null
            : new HashPointStream(this, leafIdx, targetHash, key, removed);
    }

    /// <summary>
    /// Opens a streaming cursor over all non-removed disk addresses matching <paramref name="key"/> in an ordered index.
    /// </summary>
    public IDiskAddressStream? OpenOrderedPointStream(TKey key, HashSet<RowAddress>? removed)
    {
        if (_metas.Length == 0 || key is null)
        {
            return null;
        }

        int leafIdx = this.FindOrderedLeafLowerBound(key);
        return leafIdx >= _metas.Length
            ? null
            : new OrderedPointStream(this, leafIdx, key, removed);
    }

    /// <summary>
    /// Opens a streaming cursor over all non-removed <c>(key, address)</c> pairs in an ordered range.
    /// </summary>
    public IOrderedDiskAddressStream<TKey>? OpenOrderedRangeStream(
        TKey minValue,
        TKey maxValue,
        bool includeMin,
        bool includeMax,
        HashSet<RowAddress>? removed)
    {
        if (_metas.Length == 0 || minValue is null || maxValue is null)
        {
            return null;
        }

        int leafIdx = this.FindOrderedLeafLowerBound(minValue);
        return leafIdx >= _metas.Length
            ? null
            : new OrderedRangeStream(this, leafIdx, minValue, maxValue, includeMin, includeMax, removed);
    }

    /// <summary>
    /// Opens a streaming cursor over all non-removed <c>(key, address)</c> pairs in ascending or descending order (for Top-K).
    /// </summary>
    public IOrderedDiskAddressStream<TKey>? OpenOrderedFullStream(bool descending, HashSet<RowAddress>? removed)
        => _metas.Length == 0 ? null : new OrderedFullStream(this, descending, removed);


    public bool TryFindNullUnique(HashSet<RowAddress>? removed, out RowAddress address)
    {
        for (int i = 0; i < _nullAddresses.Length; i++)
        {
            if (removed is null || !removed.Contains(_nullAddresses[i]))
            {
                address = _nullAddresses[i];
                return true;
            }
        }

        address = default;
        return false;
    }

    public int CopyNulls(HashSet<RowAddress>? removed, Span<RowAddress> destination)
    {
        int copied = 0;
        for (int i = 0; i < _nullAddresses.Length && copied < destination.Length; i++)
        {
            if (removed is null || !removed.Contains(_nullAddresses[i]))
            {
                destination[copied++] = _nullAddresses[i];
            }
        }

        return copied;
    }

    public IDiskAddressStream? OpenNullStream(HashSet<RowAddress>? removed)
        => _nullAddresses.Length > 0 ? new FilteredNullAddressStream(_nullAddresses, removed) : null;

    public static RowAddress[] MergeNullAddresses(
        DiskIndexStore<TKey>? disk,
        HashSet<RowAddress>? removed,
        bool hasNullUnique,
        RowAddress nullUniqueAddress,
        in AddressBucket nullBucket)
    {
        List<RowAddress> nulls = [];
        if (disk is not null)
        {
            for (int i = 0; i < disk._nullAddresses.Length; i++)
            {
                if (removed is null || !removed.Contains(disk._nullAddresses[i]))
                {
                    nulls.Add(disk._nullAddresses[i]);
                }
            }
        }

        if (hasNullUnique)
        {
            nulls.Add(nullUniqueAddress);
        }
        else if (!nullBucket.IsEmpty)
        {
            IndexAddressCursor cur = new(in nullBucket);
            while (cur.TryGetNext(out RowAddress addr))
            {
                nulls.Add(addr);
            }
        }

        return nulls.Count == 0 ? [] : [.. nulls];
    }

    public static uint ComputeStableHash(KeyCodec<TKey> codec, in TKey key)
    {
        if (typeof(TKey) == typeof(double))
        {
            return HashDouble(Unsafe.As<TKey, double>(ref Unsafe.AsRef(in key)));
        }

        if (typeof(TKey) == typeof(double?))
        {
            double? nullable = Unsafe.As<TKey, double?>(ref Unsafe.AsRef(in key));
            return nullable.HasValue ? HashDouble(nullable.Value) : 0U;
        }

        if (typeof(TKey) == typeof(float))
        {
            return HashSingle(Unsafe.As<TKey, float>(ref Unsafe.AsRef(in key)));
        }

        if (typeof(TKey) == typeof(float?))
        {
            float? nullable = Unsafe.As<TKey, float?>(ref Unsafe.AsRef(in key));
            return nullable.HasValue ? HashSingle(nullable.Value) : 0U;
        }

        if (typeof(TKey) == typeof(decimal))
        {
            return HashDecimal(Unsafe.As<TKey, decimal>(ref Unsafe.AsRef(in key)));
        }

        if (typeof(TKey) == typeof(decimal?))
        {
            decimal? nullable = Unsafe.As<TKey, decimal?>(ref Unsafe.AsRef(in key));
            return nullable.HasValue ? HashDecimal(nullable.Value) : 0U;
        }

        int size = codec.GetSize(in key);
        if (size == 0)
        {
            return 0U;
        }

        byte[] rented = BufferLease.ByteArrayPool.Rent(size);
        try
        {
            DataWriter writer = new(rented.AsSpan(0, size));
            try
            {
                codec.WriteCanonicalHash(ref writer, in key);
            }
            finally
            {
                writer.Dispose();
            }

            return XxHash32.Compute(rented.AsSpan(0, size));
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rented);
        }
    }

    private static uint HashDouble(double d)
    {
        if (double.IsNaN(d))
        {
            d = double.NaN;
        }
        else if (d == 0.0)
        {
            d = 0.0; // Normalize -0.0 to +0.0.
        }

        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(b, d);
        return XxHash32.Compute(b);
    }

    private static uint HashSingle(float f)
    {
        if (float.IsNaN(f))
        {
            f = float.NaN;
        }
        else if (f == 0.0f)
        {
            f = 0.0f;
        }

        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(b, f);
        return XxHash32.Compute(b);
    }

    private static uint HashDecimal(decimal value)
    {
        decimal dec = NormalizeDecimal(value);
        Span<int> bits = stackalloc int[4];
        _ = decimal.GetBits(dec, bits);
        Span<byte> b = stackalloc byte[16];
        for (int i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(b.Slice(i * 4, 4), bits[i]);
        }

        return XxHash32.Compute(b);
    }

    private static decimal NormalizeDecimal(decimal value)
    {
        if (value == 0m)
        {
            return 0m;
        }

        return value / 1.000000000000000000000000000000000m;
    }


    private LeafData GetOrLoadLeaf(int leafIndex)
    {
        lock (_cacheGate)
        {
            if (_cacheMap.TryGetValue(leafIndex, out LinkedListNode<CacheEntry>? node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Data;
            }
        }

        LeafData loaded = this.LoadLeafUncached(leafIndex);
        long budget = Math.Max(MinCacheBudgetBytes, _blockReader.CacheBudgetBytes / 4L);
        long bytesDelta = 0L;

        lock (_cacheGate)
        {
            if (_cacheMap.TryGetValue(leafIndex, out LinkedListNode<CacheEntry>? existing))
            {
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return existing.Value.Data;
            }

            LinkedListNode<CacheEntry> added = new(new CacheEntry(leafIndex, loaded));
            _lru.AddFirst(added);
            _cacheMap[leafIndex] = added;
            long updatedCachedBytes = _cachedBytes + loaded.EstimatedBytes;
            bytesDelta += loaded.EstimatedBytes;

            while (_lru.Count > 1 && updatedCachedBytes > budget)
            {
                LinkedListNode<CacheEntry> tail = _lru.Last!;
                _lru.RemoveLast();
                _ = _cacheMap.Remove(tail.Value.LeafIndex);
                updatedCachedBytes -= tail.Value.Data.EstimatedBytes;
                bytesDelta -= tail.Value.Data.EstimatedBytes;
            }

            Volatile.Write(ref _cachedBytes, updatedCachedBytes);
        }

        if (bytesDelta != 0L)
        {
            _blockReader.ReportCacheBytes(bytesDelta);
        }

        return loaded;
    }


    private int FindOrderedLeafLowerBound(TKey value)
    {
        int lo = 0;
        int hi = _metas.Length - 1;
        int ans = _metas.Length;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (this.CompareOrderedKeys(_maxKeys![mid], value) >= 0)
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

    private int FindHashLeafLowerBound(uint targetHash)
    {
        int lo = 0;
        int hi = _metas.Length - 1;
        int ans = _metas.Length;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (_maxHashes![mid] >= targetHash)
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

    private int BinarySearchLeafLowerBound(LeafData leaf, TKey value)
    {
        int lo = 0;
        int hi = leaf.Count - 1;
        int ans = leaf.Count;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (this.CompareOrderedKeys(leaf.Keys[mid], value) >= 0)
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

    private static int BinarySearchHashLowerBound(uint[] hashes, int count, uint targetHash)
    {
        int lo = 0;
        int hi = count - 1;
        int ans = count;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (hashes[mid] >= targetHash)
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool KeysEqual(TKey x, TKey y)
        => _comparer is not null ? _comparer.Equals(x, y) : EqualityComparer<TKey>.Default.Equals(x, y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CompareOrderedKeys(TKey x, TKey y) => CompareKeys(x, y, _comparison);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int CompareKeys(TKey x, TKey y, Comparison<TKey>? comparison = null)
    {
        if (comparison is not null)
        {
            return comparison(x, y);
        }

        if (typeof(TKey) == typeof(string))
        {
            return string.CompareOrdinal(
                Unsafe.As<TKey, string>(ref x),
                Unsafe.As<TKey, string>(ref y));
        }

        return Comparer<TKey>.Default.Compare(x, y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int CompareAddresses(RowAddress a, RowAddress b)
    {
        int c = a.PageId.CompareTo(b.PageId);
        if (c != 0)
        {
            return c;
        }

        c = a.SlotIndex.CompareTo(b.SlotIndex);
        return c != 0 ? c : a.Generation.CompareTo(b.Generation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteAddress(ref DataWriter writer, RowAddress address)
    {
        writer.Write(address.PageId);
        writer.Write(address.SlotIndex);
        writer.Write(address.Generation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static RowAddress ReadAddress(ref DataReader reader)
    {
        uint pageId = reader.ReadUInt32();
        ushort slot = reader.ReadUInt16();
        ushort gen = reader.ReadUInt16();
        return new RowAddress(pageId, slot, gen);
    }

    private static long EstimateKeyPayloadBytes(KeyCodec<TKey> codec, in TKey key)
    {
        if (!RuntimeHelpers.IsReferenceOrContainsReferences<TKey>())
        {
            return 0L;
        }

        long direct = IndexMemoryEstimate.KeyPayload(in key);
        if (direct > 0L)
        {
            return direct;
        }

        int serialized = codec.GetSize(in key);
        return serialized > Unsafe.SizeOf<TKey>() ? serialized : 0L;
    }

    private static long ComputeDirectoryBytes(
        KeyCodec<TKey> codec,
        LeafMeta[] metas,
        TKey[]? maxKeys,
        uint[]? maxHashes,
        RowAddress[] nullAddresses)
    {
        long bytes = 64L + 24L + ((long)metas.Length * Unsafe.SizeOf<LeafMeta>())
                         + 24L + ((long)nullAddresses.Length * Unsafe.SizeOf<RowAddress>());
        if (maxHashes is not null)
        {
            bytes += 24L + ((long)maxHashes.Length * sizeof(uint));
        }

        if (maxKeys is not null)
        {
            bytes += 24L + ((long)maxKeys.Length * Unsafe.SizeOf<TKey>());
            for (int i = 0; i < maxKeys.Length; i++)
            {
                bytes += EstimateKeyPayloadBytes(codec, in maxKeys[i]);
            }
        }

        return bytes;
    }

}
