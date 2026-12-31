// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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
    private readonly bool _isUnique;
    private readonly DirectKeyMap<TColumn>? _uniqueMap;
    private readonly Dictionary<TColumn, AddressBucket>? _multiMap;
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
    public TableIndex(
        IndexSchema schema,
        ColumnValueSelector<TRow, TColumn> selector,
        IEqualityComparer<TColumn>? customComparer = null)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(selector);

        this.Schema = schema;
        _selector = selector;
        _isUnique = schema.IsUnique;
        _comparer = customComparer ?? CreateComparer();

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

        return bytes + IndexMemoryEstimate.BucketOverflow(_nullBucket);
    }

    /// <inheritdoc/>
    public void Clear()
    {
        _uniqueMap?.Clear();
        _multiMap?.Clear();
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

            address = default;
            return false;
        }

        return _uniqueMap!.TryGetValue(value, out address);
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

        if (value is null)
        {
            return _nullBucket.CopyTo(destination);
        }

        ref AddressBucket bucket = ref CollectionsMarshal.GetValueRefOrNullRef(_multiMap!, value);
        return Unsafe.IsNullRef(ref bucket)
            ? 0
            : bucket.CopyTo(destination);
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
            return _nullBucket.IsEmpty ? default : new IndexAddressCursor(in _nullBucket);
        }

        ref AddressBucket bucket = ref CollectionsMarshal.GetValueRefOrNullRef(_multiMap!, value);
        return Unsafe.IsNullRef(ref bucket) || bucket.IsEmpty
            ? default
            : new IndexAddressCursor(in bucket);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AreValuesEqual(TColumn x, TColumn y)
    {
        if (typeof(TColumn) == typeof(string))
        {
            return string.Equals(
                Unsafe.As<TColumn, string?>(ref x),
                Unsafe.As<TColumn, string?>(ref y),
                StringComparison.Ordinal);
        }

        if (_comparer is not null)
        {
            return _comparer.Equals(x, y);
        }

        return EqualityComparer<TColumn>.Default.Equals(x, y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ContainsUnique(TColumn value)
        => value is null ? _hasNullUnique : _uniqueMap!.ContainsKey(value);

    private void InsertValue(RowAddress address, TColumn value)
    {
        if (_isUnique)
        {
            if (value is null)
            {
                if (_hasNullUnique)
                {
                    throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
                }

                _hasNullUnique = true;
                _nullUniqueAddress = address;
                return;
            }

            if (!_uniqueMap!.TryAdd(value, address))
            {
                throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
            }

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
        if (_isUnique)
        {
            if (value is null)
            {
                if (_hasNullUnique && _nullUniqueAddress == address)
                {
                    _hasNullUnique = false;
                    _nullUniqueAddress = default;
                }

                return;
            }

            if (_uniqueMap!.TryGetValue(value, out RowAddress existing) && existing == address)
            {
                _ = _uniqueMap.Remove(value);
            }

            return;
        }

        if (value is null)
        {
            _ = _nullBucket.Remove(address);
            return;
        }

        ref AddressBucket bucket = ref CollectionsMarshal.GetValueRefOrNullRef(_multiMap!, value);
        if (!Unsafe.IsNullRef(ref bucket) &&
            bucket.Remove(address) &&
            bucket.IsEmpty)
        {
            _ = _multiMap!.Remove(value);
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
