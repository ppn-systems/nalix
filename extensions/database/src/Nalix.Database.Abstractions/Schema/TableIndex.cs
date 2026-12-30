// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Maintains a strongly typed, zero-boxing secondary or unique index over a single column of <typeparamref name="TRow"/>.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
/// <typeparam name="TColumn">The indexed column type.</typeparam>
public sealed class TableIndex<TRow, TColumn> : ITableIndex<TRow>
    where TRow : struct
{
    private readonly struct IndexKey(TColumn value)
    {
        public readonly TColumn Value = value;
    }

    private sealed class IndexKeyComparer(IEqualityComparer<TColumn> inner) : IEqualityComparer<IndexKey>
    {
        public bool Equals(IndexKey x, IndexKey y)
            => inner.Equals(x.Value, y.Value);

        public int GetHashCode([DisallowNull] IndexKey obj)
            => obj.Value is null ? 0 : inner.GetHashCode(obj.Value);
    }

    private readonly ColumnValueSelector<TRow, TColumn> _selector;
    private readonly IEqualityComparer<TColumn> _comparer;
    private readonly bool _isUnique;
    private readonly Dictionary<IndexKey, RowAddress>? _uniqueMap;
    private readonly Dictionary<IndexKey, HashSet<RowAddress>>? _multiMap;
    private bool _hasNullUnique;
    private RowAddress _nullUniqueAddress;
    private HashSet<RowAddress>? _nullMultiSet;

    /// <inheritdoc/>
    public IndexSchema Schema { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableIndex{TRow, TColumn}"/> class.
    /// </summary>
    /// <param name="schema">The index schema metadata.</param>
    /// <param name="selector">The zero-allocation column value selector.</param>
    public TableIndex(IndexSchema schema, ColumnValueSelector<TRow, TColumn> selector)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(selector);

        this.Schema = schema;
        _selector = selector;
        _isUnique = schema.IsUnique;
        _comparer = CreateComparer();

        IndexKeyComparer keyComparer = new(_comparer);
        if (_isUnique)
        {
            _uniqueMap = new Dictionary<IndexKey, RowAddress>(keyComparer);
        }
        else
        {
            _multiMap = new Dictionary<IndexKey, HashSet<RowAddress>>(keyComparer);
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
        if (_comparer.Equals(oldValue, newValue))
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
        if (_comparer.Equals(oldValue, newValue))
        {
            return;
        }

        this.RemoveValue(address, oldValue);
        this.InsertValue(address, newValue);
    }

    /// <inheritdoc/>
    public void Remove(RowAddress address, in TRow row)
        => this.RemoveValue(address, _selector(in row));

    /// <inheritdoc/>
    public void Clear()
    {
        _uniqueMap?.Clear();
        _multiMap?.Clear();
        _hasNullUnique = false;
        _nullUniqueAddress = default;
        _nullMultiSet?.Clear();
    }

    /// <summary>
    /// Attempts to locate the unique row address matching <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The indexed column value to look up.</param>
    /// <param name="address">Receives the matching <see cref="RowAddress"/> if found.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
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

        return _uniqueMap!.TryGetValue(new IndexKey(value), out address);
    }

    /// <summary>
    /// Copies up to <paramref name="destination"/> length matching row addresses for <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The indexed column value to look up.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of addresses copied.</returns>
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

        HashSet<RowAddress>? set;
        if (value is null)
        {
            set = _nullMultiSet;
        }
        else if (!_multiMap!.TryGetValue(new IndexKey(value), out set))
        {
            return 0;
        }

        if (set is null || set.Count == 0)
        {
            return 0;
        }

        int copied = 0;
        foreach (RowAddress addr in set)
        {
            if (copied >= destination.Length)
            {
                break;
            }

            destination[copied++] = addr;
        }

        return copied;
    }

    private bool ContainsUnique(TColumn value)
        => value is null ? _hasNullUnique : _uniqueMap!.ContainsKey(new IndexKey(value));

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

            if (!_uniqueMap!.TryAdd(new IndexKey(value), address))
            {
                throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
            }

            return;
        }

        if (value is null)
        {
            _nullMultiSet ??= new HashSet<RowAddress>();
            _ = _nullMultiSet.Add(address);
            return;
        }

        IndexKey key = new(value);
        if (!_multiMap!.TryGetValue(key, out HashSet<RowAddress>? set))
        {
            set = new HashSet<RowAddress>();
            _multiMap.Add(key, set);
        }

        _ = set.Add(address);
    }

    private void RemoveValue(RowAddress address, TColumn value)
    {
        if (_isUnique)
        {
            if (value is null)
            {
                _hasNullUnique = false;
                _nullUniqueAddress = default;
                return;
            }

            _ = _uniqueMap!.Remove(new IndexKey(value));
            return;
        }

        if (value is null)
        {
            _ = _nullMultiSet?.Remove(address);
            return;
        }

        IndexKey key = new(value);
        if (_multiMap!.TryGetValue(key, out HashSet<RowAddress>? set))
        {
            _ = set.Remove(address);
            if (set.Count == 0)
            {
                _ = _multiMap.Remove(key);
            }
        }
    }

    private static IEqualityComparer<TColumn> CreateComparer()
    {
        if (typeof(TColumn) == typeof(string))
        {
            return (IEqualityComparer<TColumn>)(object)StringComparer.Ordinal;
        }

        if (typeof(TColumn) == typeof(byte[]))
        {
            return (IEqualityComparer<TColumn>)(object)ByteArrayComparer.Instance;
        }

        return EqualityComparer<TColumn>.Default;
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
}
