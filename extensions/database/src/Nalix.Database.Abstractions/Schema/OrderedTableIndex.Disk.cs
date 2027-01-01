// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

public sealed partial class OrderedTableIndex<TRow, TColumn>
{
    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool SupportsDiskSnapshot => _keyCodec is not null;

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public DiskIndexPendingHandle WriteDiskSnapshot(IDiskIndexWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        KeyCodec<TColumn> codec = _keyCodec
            ?? throw new NotSupportedException($"Index '{this.Schema.Name}' does not have a key codec.");

        bool overlayHasEntries = _leaves.Count > 0;
        bool overlayHasNulls = _hasNullUnique || !_nullBucket.IsEmpty;
        bool hasRemovals = _removedAddresses is { Count: > 0 };
        bool overlayEmpty = !overlayHasEntries && !overlayHasNulls && !hasRemovals;

        List<DiskIndexStore<TColumn>.OrderedEntry> overlaySorted = [];
        if (overlayHasEntries)
        {
            List<RowAddress> bucketAddrs = [];
            for (int l = 0; l < _leaves.Count; l++)
            {
                OrderedLeafBlock<TColumn> leaf = _leaves[l];
                for (int e = 0; e < leaf.Count; e++)
                {
                    TColumn key = leaf.Keys[e];
                    ref AddressBucket bucket = ref leaf.Buckets[e];
                    if (bucket.Overflow is null && bucket.Count == 1)
                    {
                        overlaySorted.Add(new DiskIndexStore<TColumn>.OrderedEntry(key, bucket.GetInline(0)));
                        continue;
                    }

                    bucketAddrs.Clear();
                    IndexAddressCursor cur = new(in bucket);
                    while (cur.TryGetNext(out RowAddress addr))
                    {
                        bucketAddrs.Add(addr);
                    }

                    bucketAddrs.Sort(static (a, b) => DiskIndexStore<TColumn>.CompareAddresses(a, b));
                    for (int a = 0; a < bucketAddrs.Count; a++)
                    {
                        overlaySorted.Add(new DiskIndexStore<TColumn>.OrderedEntry(key, bucketAddrs[a]));
                    }
                }
            }
        }

        RowAddress[] nullAddresses = DiskIndexStore<TColumn>.MergeNullAddresses(
            _disk,
            _removedAddresses,
            _hasNullUnique,
            _nullUniqueAddress,
            in _nullBucket);
        HashSet<RowAddress>? removed = _removedAddresses;
        Func<TColumn, RowAddress, bool>? skip = removed is { Count: > 0 }
            ? (_, addr) => removed.Contains(addr)
            : null;

        return DiskIndexStore<TColumn>.WriteMergedOrdered(
            writer,
            codec,
            _customComparison,
            _disk,
            overlaySorted,
            skip,
            nullAddresses,
            overlayEmpty);
    }

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void LoadDiskSnapshot(IDiskIndexReader reader, IDiskBlockReader blockReader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(blockReader);
        KeyCodec<TColumn> codec = _keyCodec
            ?? throw new NotSupportedException($"Index '{this.Schema.Name}' does not have a key codec.");

        this.Clear();
        _disk = DiskIndexStore<TColumn>.ReadDirectory(reader, blockReader, codec, _customComparison, isHashMode: false);
    }

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void AdoptDiskSnapshot(IDiskBlockReader blockReader, DiskIndexPendingHandle pending)
    {
        ArgumentNullException.ThrowIfNull(blockReader);
        ArgumentNullException.ThrowIfNull(pending);

        this.ClearOverlay(releaseBuffers: true);
        _removedAddresses = null;
        _ = _disk?.EvictCachedBlocks();
        _disk = DiskIndexStore<TColumn>.FromPending(blockReader, pending);
    }

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void VerifyDiskBlocks() => _disk?.VerifyAllBlocks();

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int EvictCachedDiskBlocks() => _disk?.EvictCachedBlocks() ?? 0;

    private void ClearOverlay(bool releaseBuffers = false)
    {
        for (int i = 0; i < _leaves.Count; i++)
        {
            OrderedLeafBlock<TColumn> leaf = _leaves[i];
            if (leaf.Count > 0)
            {
                Array.Clear(leaf.Keys, 0, leaf.Count);
                Array.Clear(leaf.Buckets, 0, leaf.Count);
                leaf.Count = 0;
            }

            if (!releaseBuffers)
            {
                this.ReturnLeaf(leaf);
            }
        }

        _leaves.Clear();
        if (releaseBuffers)
        {
            _leaves.TrimExcess();
            _freeLeaves.Clear();
        }

        _hasNullUnique = false;
        _nullUniqueAddress = default;
        _nullBucket = default;
    }

    private int CopyTopWithDisk(Span<RowAddress> destination, bool descending)
    {
        int copied = 0;
        if (!descending)
        {
            copied += this.CopyNullEntries(destination);
            copied += _disk!.CopyNulls(_removedAddresses, destination[copied..]);
            if (copied >= destination.Length)
            {
                return copied;
            }
        }

        IOrderedDiskAddressStream<TColumn>? diskStream = _disk!.OpenOrderedFullStream(descending, _removedAddresses);
        int memLeafIdx = descending ? _leaves.Count - 1 : 0;
        int memEntryIdx = descending && _leaves.Count > 0 ? _leaves[^1].Count - 1 : 0;
        IndexAddressCursor memBucket = default;
        bool hasMemBucket = false;
        TColumn memBucketKey = default!;

        bool AdvanceMem(ref IndexAddressCursor bucketCursor, out TColumn key, out RowAddress addr)
        {
            while (true)
            {
                if (hasMemBucket)
                {
                    if (bucketCursor.TryGetNext(out addr))
                    {
                        key = memBucketKey;
                        return true;
                    }

                    hasMemBucket = false;
                    memEntryIdx += descending ? -1 : 1;
                }

                while (memLeafIdx >= 0 && memLeafIdx < _leaves.Count)
                {
                    OrderedLeafBlock<TColumn> leaf = _leaves[memLeafIdx];
                    if (descending ? memEntryIdx < 0 : memEntryIdx >= leaf.Count)
                    {
                        memLeafIdx += descending ? -1 : 1;
                        if (memLeafIdx >= 0 && memLeafIdx < _leaves.Count)
                        {
                            memEntryIdx = descending ? _leaves[memLeafIdx].Count - 1 : 0;
                        }

                        continue;
                    }

                    memBucketKey = leaf.Keys[memEntryIdx];
                    ref AddressBucket bucket = ref leaf.Buckets[memEntryIdx];
                    if (bucket.Overflow is null && bucket.Count == 1)
                    {
                        key = memBucketKey;
                        addr = bucket.GetInline(0);
                        memEntryIdx += descending ? -1 : 1;
                        return true;
                    }

                    bucketCursor = new IndexAddressCursor(in bucket);
                    hasMemBucket = true;
                    break;
                }

                if (!hasMemBucket)
                {
                    key = default!;
                    addr = RowAddress.Null;
                    return false;
                }
            }
        }

        bool hasMem = AdvanceMem(ref memBucket, out TColumn mk, out RowAddress ma);
        TColumn dk = default!;
        RowAddress da = RowAddress.Null;
        bool hasDisk = diskStream is not null && diskStream.TryGetNext(out dk, out da);

        while (copied < destination.Length && (hasMem || hasDisk))
        {
            if (!hasDisk)
            {
                destination[copied++] = ma;
                hasMem = AdvanceMem(ref memBucket, out mk, out ma);
            }
            else if (!hasMem)
            {
                destination[copied++] = da;
                hasDisk = diskStream!.TryGetNext(out dk, out da);
            }
            else
            {
                int cmp = CompareKeys(mk, dk, _customComparison);
                bool takeMem = descending ? cmp >= 0 : cmp <= 0;
                if (takeMem)
                {
                    destination[copied++] = ma;
                    hasMem = AdvanceMem(ref memBucket, out mk, out ma);
                }
                else
                {
                    destination[copied++] = da;
                    hasDisk = diskStream!.TryGetNext(out dk, out da);
                }
            }
        }

        if (descending && copied < destination.Length)
        {
            copied += this.CopyNullEntries(destination[copied..]);
            copied += _disk!.CopyNulls(_removedAddresses, destination[copied..]);
        }

        return copied;
    }
}
