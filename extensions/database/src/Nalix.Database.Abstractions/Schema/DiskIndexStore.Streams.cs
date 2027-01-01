// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

internal interface IDiskAddressStream
{
    bool TryGetNext(out RowAddress address);
}

internal interface IOrderedDiskAddressStream<TColumn>
{
    bool TryGetNext(out TColumn key, out RowAddress address);
}

internal sealed class FilteredNullAddressStream(RowAddress[] addresses, HashSet<RowAddress>? removed) : IDiskAddressStream
{
    private int _index;

    public bool TryGetNext(out RowAddress address)
    {
        while (_index < addresses.Length)
        {
            RowAddress candidate = addresses[_index++];
            if (removed is null || !removed.Contains(candidate))
            {
                address = candidate;
                return true;
            }
        }

        address = RowAddress.Null;
        return false;
    }
}

internal sealed partial class DiskIndexStore<TKey>
{
    internal readonly record struct OrderedEntry(TKey Key, RowAddress Address);

    internal readonly record struct HashEntry(uint Hash, TKey Key, RowAddress Address);

    private readonly record struct LeafMeta(long Offset, int Length, uint Hash, int Count);

    private readonly record struct CacheEntry(int LeafIndex, LeafData Data);

    private sealed class LeafData(TKey[] keys, RowAddress[] addresses, uint[]? hashes, int count, long estimatedBytes)
    {
        public TKey[] Keys { get; } = keys;

        public RowAddress[] Addresses { get; } = addresses;

        public uint[]? Hashes { get; } = hashes;

        public int Count { get; } = count;

        public long EstimatedBytes { get; } = estimatedBytes;
    }

    private sealed class PendingState(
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
        public KeyCodec<TKey> Codec { get; } = codec;

        public Comparison<TKey>? Comparison { get; } = comparison;

        public IEqualityComparer<TKey>? Comparer { get; } = comparer;

        public bool IsHashMode { get; } = isHashMode;

        public LeafMeta[] Metas { get; } = metas;

        public TKey[]? MaxKeys { get; } = maxKeys;

        public uint[]? MaxHashes { get; } = maxHashes;

        public RowAddress[] NullAddresses { get; } = nullAddresses;

        public int EntryCount { get; } = entryCount;
    }

    private sealed class HashPointStream(
        DiskIndexStore<TKey> owner,
        int startLeaf,
        uint targetHash,
        TKey targetKey,
        HashSet<RowAddress>? removed) : IDiskAddressStream
    {
        private int _leafIdx = startLeaf;
        private LeafData? _leaf;
        private int _entryIdx;
        private bool _done;

        public bool TryGetNext(out RowAddress address)
        {
            while (!_done)
            {
                if (_leaf is null)
                {
                    if (_leafIdx >= owner._metas.Length)
                    {
                        _done = true;
                        break;
                    }

                    _leaf = owner.GetOrLoadLeaf(_leafIdx);
                    _entryIdx = BinarySearchHashLowerBound(_leaf.Hashes!, _leaf.Count, targetHash);
                }

                while (_entryIdx < _leaf.Count)
                {
                    uint h = _leaf.Hashes![_entryIdx];
                    if (h != targetHash)
                    {
                        _done = true;
                        address = RowAddress.Null;
                        return false;
                    }

                    TKey key = _leaf.Keys[_entryIdx];
                    RowAddress candidate = _leaf.Addresses[_entryIdx];
                    _entryIdx++;
                    if ((removed is null || !removed.Contains(candidate)) && owner.KeysEqual(key, targetKey))
                    {
                        address = candidate;
                        return true;
                    }
                }

                if (owner._maxHashes![_leafIdx] > targetHash)
                {
                    _done = true;
                    break;
                }

                _leafIdx++;
                _leaf = null;
            }

            address = RowAddress.Null;
            return false;
        }
    }

    private sealed class OrderedPointStream(
        DiskIndexStore<TKey> owner,
        int startLeaf,
        TKey targetKey,
        HashSet<RowAddress>? removed) : IDiskAddressStream
    {
        private int _leafIdx = startLeaf;
        private LeafData? _leaf;
        private int _entryIdx;
        private bool _done;

        public bool TryGetNext(out RowAddress address)
        {
            while (!_done)
            {
                if (_leaf is null)
                {
                    if (_leafIdx >= owner._metas.Length)
                    {
                        _done = true;
                        break;
                    }

                    _leaf = owner.GetOrLoadLeaf(_leafIdx);
                    _entryIdx = owner.BinarySearchLeafLowerBound(_leaf, targetKey);
                }

                while (_entryIdx < _leaf.Count)
                {
                    if (owner.CompareOrderedKeys(_leaf.Keys[_entryIdx], targetKey) != 0)
                    {
                        _done = true;
                        address = RowAddress.Null;
                        return false;
                    }

                    RowAddress candidate = _leaf.Addresses[_entryIdx];
                    _entryIdx++;
                    if (removed is null || !removed.Contains(candidate))
                    {
                        address = candidate;
                        return true;
                    }
                }

                if (owner.CompareOrderedKeys(owner._maxKeys![_leafIdx], targetKey) > 0)
                {
                    _done = true;
                    break;
                }

                _leafIdx++;
                _leaf = null;
            }

            address = RowAddress.Null;
            return false;
        }
    }

    private sealed class OrderedRangeStream(
        DiskIndexStore<TKey> owner,
        int startLeaf,
        TKey minValue,
        TKey maxValue,
        bool includeMin,
        bool includeMax,
        HashSet<RowAddress>? removed) : IOrderedDiskAddressStream<TKey>
    {
        private int _leafIdx = startLeaf;
        private LeafData? _leaf;
        private int _entryIdx;
        private bool _positioned;
        private bool _pastMin = includeMin;
        private bool _done;

        public bool TryGetNext(out TKey key, out RowAddress address)
        {
            while (!_done)
            {
                if (_leaf is null)
                {
                    if (_leafIdx >= owner._metas.Length)
                    {
                        _done = true;
                        break;
                    }

                    _leaf = owner.GetOrLoadLeaf(_leafIdx);
                    if (!_positioned)
                    {
                        _positioned = true;
                        _entryIdx = owner.BinarySearchLeafLowerBound(_leaf, minValue);
                    }
                    else
                    {
                        _entryIdx = 0;
                    }
                }

                while (_entryIdx < _leaf.Count)
                {
                    TKey k = _leaf.Keys[_entryIdx];
                    if (!_pastMin)
                    {
                        if (owner.CompareOrderedKeys(k, minValue) == 0)
                        {
                            _entryIdx++;
                            continue;
                        }

                        _pastMin = true;
                    }

                    int maxCmp = owner.CompareOrderedKeys(k, maxValue);
                    if (maxCmp > 0 || (maxCmp == 0 && !includeMax))
                    {
                        _done = true;
                        key = default!;
                        address = RowAddress.Null;
                        return false;
                    }

                    RowAddress candidate = _leaf.Addresses[_entryIdx];
                    _entryIdx++;
                    if (removed is null || !removed.Contains(candidate))
                    {
                        key = k;
                        address = candidate;
                        return true;
                    }
                }

                _leafIdx++;
                _leaf = null;
            }

            key = default!;
            address = RowAddress.Null;
            return false;
        }
    }

    private sealed class OrderedFullStream(
        DiskIndexStore<TKey> owner,
        bool descending,
        HashSet<RowAddress>? removed) : IOrderedDiskAddressStream<TKey>
    {
        private int _leafIdx = descending ? owner._metas.Length - 1 : 0;
        private LeafData? _leaf;
        private int _entryIdx;
        private bool _done;

        public bool TryGetNext(out TKey key, out RowAddress address)
        {
            while (!_done)
            {
                if (_leaf is null)
                {
                    if (_leafIdx < 0 || _leafIdx >= owner._metas.Length)
                    {
                        _done = true;
                        break;
                    }

                    _leaf = owner.GetOrLoadLeaf(_leafIdx);
                    _entryIdx = descending ? _leaf.Count - 1 : 0;
                }

                while (descending ? _entryIdx >= 0 : _entryIdx < _leaf.Count)
                {
                    TKey k = _leaf.Keys[_entryIdx];
                    RowAddress candidate = _leaf.Addresses[_entryIdx];
                    _entryIdx += descending ? -1 : 1;
                    if (removed is null || !removed.Contains(candidate))
                    {
                        key = k;
                        address = candidate;
                        return true;
                    }
                }

                _leafIdx += descending ? -1 : 1;
                _leaf = null;
            }

            key = default!;
            address = RowAddress.Null;
            return false;
        }
    }
}
