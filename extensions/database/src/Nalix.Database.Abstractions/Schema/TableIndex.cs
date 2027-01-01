// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Abstractions.Schema;

#pragma warning disable CS8714

/// <summary>
/// Maintains a strongly typed, zero-boxing hash secondary or unique index over a single column or composite tuple of <typeparamref name="TRow"/>.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
/// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
public sealed class TableIndex<TRow, TColumn> : ITypedTableIndex<TRow, TColumn>
    where TRow : struct
{
    private readonly ColumnValueSelector<TRow, TColumn> _selector;
    private readonly IEqualityComparer<TColumn>? _comparer;
    private readonly KeyCodec<TColumn>? _keyCodec;
    private readonly bool _isUnique;
    private readonly DirectKeyMap<TColumn>? _uniqueMap;
    private readonly Dictionary<TColumn, AddressBucket>? _multiMap;
    private DiskIndexStore<TColumn>? _disk;
    private HashSet<RowAddress>? _removedAddresses;
    private bool _hasNullUnique;
    private RowAddress _nullUniqueAddress;
    private AddressBucket _nullBucket;

    /// <inheritdoc/>
    public IndexSchema Schema { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableIndex{TRow, TColumn}"/> class.
    /// </summary>
    /// <param name="schema">The index schema metadata.</param>
    /// <param name="selector">The zero-allocation column value selector.</param>
    /// <param name="customComparer">Optional custom equality comparer for <typeparamref name="TColumn"/>.</param>
    /// <param name="keyCodec">Optional compile-time generated key codec enabling on-disk snapshot storage.</param>
    public TableIndex(
        IndexSchema schema,
        ColumnValueSelector<TRow, TColumn> selector,
        IEqualityComparer<TColumn>? customComparer = null,
        KeyCodec<TColumn>? keyCodec = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(selector);

        this.Schema = schema;
        _selector = selector;
        _isUnique = schema.IsUnique;
        _comparer = customComparer ?? CreateComparer();
        _keyCodec = keyCodec;

        if (_isUnique)
        {
            _uniqueMap = new DirectKeyMap<TColumn>(_comparer);
        }
        else
        {
            _multiMap = _comparer is null
                ? new Dictionary<TColumn, AddressBucket>()
                : new Dictionary<TColumn, AddressBucket>(_comparer);
        }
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
        if (this.AreValuesEqual(oldValue, newValue))
        {
            return;
        }

        if (this.ContainsUnique(newValue))
        {
            throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
        }
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Insert(RowAddress address, in TRow row)
        => this.InsertValue(address, _selector(in row));

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Update(RowAddress address, in TRow oldRow, in TRow newRow)
    {
        TColumn oldValue = _selector(in oldRow);
        TColumn newValue = _selector(in newRow);
        if (this.AreValuesEqual(oldValue, newValue))
        {
            return;
        }

        this.RemoveValue(address, oldValue);
        this.InsertValue(address, newValue);
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Remove(RowAddress address, in TRow row)
        => this.RemoveValue(address, _selector(in row));

    /// <inheritdoc/>
    public long EstimateResidentBytes()
    {
        long bytes = 0L;
        if (_uniqueMap is not null)
        {
            bytes += _uniqueMap.EstimateResidentBytes();
        }

        if (_multiMap is not null)
        {
            bytes += IndexMemoryEstimate.Dictionary(_multiMap.Count, Unsafe.SizeOf<TColumn>(), Unsafe.SizeOf<AddressBucket>());
            foreach (KeyValuePair<TColumn, AddressBucket> entry in _multiMap)
            {
                bytes += IndexMemoryEstimate.KeyPayload(entry.Key);
                bytes += IndexMemoryEstimate.BucketOverflow(entry.Value);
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

        return bytes + IndexMemoryEstimate.BucketOverflow(_nullBucket);
    }

    /// <inheritdoc/>
    public void Clear()
    {
        this.ClearOverlay();
        _ = _disk?.EvictCachedBlocks();
        _disk = null;
        _removedAddresses = null;
    }

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool SupportsDiskSnapshot
        => _keyCodec is not null &&
           !(typeof(TColumn) == typeof(string) &&
             _comparer is not null &&
             !ReferenceEquals(_comparer, StringComparer.Ordinal) &&
             !ReferenceEquals(_comparer, EqualityComparer<string>.Default));

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public DiskIndexPendingHandle WriteDiskSnapshot(IDiskIndexWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        KeyCodec<TColumn> codec = _keyCodec
            ?? throw new NotSupportedException($"Index '{this.Schema.Name}' does not have a key codec.");

        bool overlayHasEntries = (_uniqueMap is { Count: > 0 }) || (_multiMap is { Count: > 0 });
        bool overlayHasNulls = _hasNullUnique || !_nullBucket.IsEmpty;
        bool hasRemovals = _removedAddresses is { Count: > 0 };
        bool overlayEmpty = !overlayHasEntries && !overlayHasNulls && !hasRemovals;

        List<DiskIndexStore<TColumn>.HashEntry> overlaySorted = [];
        if (overlayHasEntries)
        {
            if (_uniqueMap is not null)
            {
                List<KeyValuePair<TColumn, RowAddress>> pairs = [];
                _uniqueMap.CopyOverlayEntries(pairs);
                for (int i = 0; i < pairs.Count; i++)
                {
                    TColumn k = pairs[i].Key;
                    overlaySorted.Add(new DiskIndexStore<TColumn>.HashEntry(
                        DiskIndexStore<TColumn>.ComputeStableHash(codec, in k),
                        k,
                        pairs[i].Value));
                }
            }
            else if (_multiMap is not null)
            {
                foreach (KeyValuePair<TColumn, AddressBucket> kvp in _multiMap)
                {
                    TColumn k = kvp.Key;
                    uint h = DiskIndexStore<TColumn>.ComputeStableHash(codec, in k);
                    AddressBucket bucket = kvp.Value;
                    IndexAddressCursor cur = new(in bucket);
                    while (cur.TryGetNext(out RowAddress addr))
                    {
                        overlaySorted.Add(new DiskIndexStore<TColumn>.HashEntry(h, k, addr));
                    }
                }
            }

            overlaySorted.Sort(static (a, b) =>
            {
                int c = a.Hash.CompareTo(b.Hash);
                return c != 0 ? c : DiskIndexStore<TColumn>.CompareAddresses(a.Address, b.Address);
            });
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

        return DiskIndexStore<TColumn>.WriteMergedHash(writer, codec, _disk, overlaySorted, skip, nullAddresses, overlayEmpty);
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
        _disk = DiskIndexStore<TColumn>.ReadDirectory(reader, blockReader, codec, comparison: null, isHashMode: true);
    }

    /// <inheritdoc/>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public void AdoptDiskSnapshot(IDiskBlockReader blockReader, DiskIndexPendingHandle pending)
    {
        ArgumentNullException.ThrowIfNull(blockReader);
        ArgumentNullException.ThrowIfNull(pending);

        this.ClearOverlay();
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

    private void ClearOverlay()
    {
        _uniqueMap?.Clear();
        if (_multiMap is not null)
        {
            _multiMap.Clear();
            _multiMap.TrimExcess(0);
        }

        _hasNullUnique = false;
        _nullUniqueAddress = default;
        _nullBucket = default;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

        if (_uniqueMap!.TryGetValue(value, out address))
        {
            return true;
        }

        return _disk is not null && _disk.TryFindHashUnique(value, this.AreValuesEqual, _removedAddresses, out address);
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

        ref AddressBucket bucket = ref CollectionsMarshal.GetValueRefOrNullRef(_multiMap!, value);
        if (!Unsafe.IsNullRef(ref bucket))
        {
            copied += bucket.CopyTo(destination);
        }

        if (_disk is not null && copied < destination.Length)
        {
            IDiskAddressStream? stream = _disk.OpenHashPointStream(value, this.AreValuesEqual, _removedAddresses);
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

        IDiskAddressStream? diskStream = _disk?.OpenHashPointStream(value, this.AreValuesEqual, _removedAddresses);
        ref AddressBucket bucket = ref CollectionsMarshal.GetValueRefOrNullRef(_multiMap!, value);
        if (Unsafe.IsNullRef(ref bucket) || bucket.IsEmpty)
        {
            return diskStream is null ? default : new IndexAddressCursor(diskStream);
        }

        return new IndexAddressCursor(in bucket, diskStream);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AreValuesEqual(TColumn x, TColumn y)
    {
        if (_comparer is not null)
        {
            return _comparer.Equals(x, y);
        }

        if (typeof(TColumn) == typeof(string))
        {
            return string.Equals(
                Unsafe.As<TColumn, string?>(ref x),
                Unsafe.As<TColumn, string?>(ref y),
                StringComparison.Ordinal);
        }

        return EqualityComparer<TColumn>.Default.Equals(x, y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ContainsUnique(TColumn value)
        => this.TryFindUnique(value, out _);

    private void InsertValue(RowAddress address, TColumn value)
    {
        if (_isUnique)
        {
            if (this.ContainsUnique(value))
            {
                throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
            }

            if (value is null)
            {
                _hasNullUnique = true;
                _nullUniqueAddress = address;
                return;
            }

            _ = _uniqueMap!.TryAdd(value, address);
            return;
        }

        if (value is null)
        {
            _nullBucket.Add(address);
            return;
        }

        ref AddressBucket bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(_multiMap!, value, out _);
        bucket.Add(address);
    }

    private void RemoveValue(RowAddress address, TColumn value)
    {
        bool removedFromOverlay = false;
        if (_isUnique)
        {
            if (value is null)
            {
                if (_hasNullUnique && _nullUniqueAddress == address)
                {
                    _hasNullUnique = false;
                    _nullUniqueAddress = default;
                    removedFromOverlay = true;
                }
            }
            else if (_uniqueMap!.TryGetValue(value, out RowAddress existing) && existing == address)
            {
                _ = _uniqueMap.Remove(value);
                removedFromOverlay = true;
            }
        }
        else if (value is null)
        {
            removedFromOverlay = _nullBucket.Remove(address);
        }
        else
        {
            ref AddressBucket bucket = ref CollectionsMarshal.GetValueRefOrNullRef(_multiMap!, value);
            if (!Unsafe.IsNullRef(ref bucket) && bucket.Remove(address))
            {
                removedFromOverlay = true;
                if (bucket.IsEmpty)
                {
                    _ = _multiMap!.Remove(value);
                }
            }
        }

        if (!removedFromOverlay && _disk is not null)
        {
            _removedAddresses ??= [];
            _ = _removedAddresses.Add(address);
        }
    }

    private static IEqualityComparer<TColumn>? CreateComparer()
    {
        if (typeof(TColumn) == typeof(string))
        {
            return (IEqualityComparer<TColumn>)(object)StringComparer.Ordinal;
        }

        if (typeof(TColumn) == typeof(byte[]))
        {
            return (IEqualityComparer<TColumn>)(object)ByteArrayComparer.Instance;
        }

        if (typeof(TColumn) == typeof(ReadOnlyMemory<byte>))
        {
            return (IEqualityComparer<TColumn>)(object)ReadOnlyMemoryByteComparer.Instance;
        }

        return null;
    }

    private sealed class ByteArrayComparer : IEqualityComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }

            if (x is null || y is null)
            {
                return false;
            }

            return x.AsSpan().SequenceEqual(y);
        }

        public int GetHashCode(byte[] obj)
            => obj.Length == 0 ? 0 : unchecked((int)XxHash32.Compute(obj));
    }

    private sealed class ReadOnlyMemoryByteComparer : IEqualityComparer<ReadOnlyMemory<byte>>
    {
        public static readonly ReadOnlyMemoryByteComparer Instance = new();

        public bool Equals(ReadOnlyMemory<byte> x, ReadOnlyMemory<byte> y)
            => x.Span.SequenceEqual(y.Span);

        public int GetHashCode(ReadOnlyMemory<byte> obj)
            => obj.IsEmpty ? 0 : unchecked((int)XxHash32.Compute(obj.Span));
    }
}

#pragma warning restore CS8714
