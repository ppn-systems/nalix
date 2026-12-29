// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Indexing;

/// <summary>
/// Maintains a secondary or unique index over a single <see cref="ColumnSchema"/>,
/// hashing raw fixed/blob bytes without boxing.
/// </summary>
internal sealed class SecondaryColumnIndex
{
    private readonly ColumnSchema _column;
    private readonly bool _isUnique;
    private readonly Dictionary<ColumnValueKey, RowAddress> _uniqueMap = new();
    private readonly Dictionary<ColumnValueKey, HashSet<RowAddress>> _multiMap = new();

    public IndexSchema Schema { get; }

    public SecondaryColumnIndex(IndexSchema schema, ColumnSchema column)
    {
        this.Schema = schema;
        _column = column;
        _isUnique = schema.IsUnique;
    }

    public void ValidateInsert(ReadOnlySpan<byte> fixedRow, IRowBlobReader blobReader)
    {
        if (!_isUnique)
        {
            return;
        }

        ColumnValueKey key = this.EXTRACT_KEY(fixedRow, blobReader);
        if (_uniqueMap.ContainsKey(key))
        {
            throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
        }
    }

    public void ValidateUpdate(ReadOnlySpan<byte> oldFixedRow, ReadOnlySpan<byte> newFixedRow, IRowBlobReader blobReader)
    {
        if (!_isUnique)
        {
            return;
        }

        ColumnValueKey oldKey = this.EXTRACT_KEY(oldFixedRow, blobReader);
        ColumnValueKey newKey = this.EXTRACT_KEY(newFixedRow, blobReader);
        if (oldKey.Equals(newKey))
        {
            return;
        }

        if (_uniqueMap.ContainsKey(newKey))
        {
            throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
        }
    }

    public void Insert(RowAddress address, ReadOnlySpan<byte> fixedRow, IRowBlobReader blobReader)
    {
        ColumnValueKey key = this.EXTRACT_KEY(fixedRow, blobReader);
        if (_isUnique)
        {
            if (!_uniqueMap.TryAdd(key, address))
            {
                throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
            }

            return;
        }

        if (!_multiMap.TryGetValue(key, out HashSet<RowAddress>? set))
        {
            set = new HashSet<RowAddress>();
            _multiMap.Add(key, set);
        }

        _ = set.Add(address);
    }

    public void Update(RowAddress address, ReadOnlySpan<byte> oldFixedRow, ReadOnlySpan<byte> newFixedRow, IRowBlobReader blobReader)
    {
        ColumnValueKey oldKey = this.EXTRACT_KEY(oldFixedRow, blobReader);
        ColumnValueKey newKey = this.EXTRACT_KEY(newFixedRow, blobReader);
        if (oldKey.Equals(newKey))
        {
            return;
        }

        this.REMOVE_BY_KEY(address, oldKey);
        this.INSERT_BY_KEY(address, newKey);
    }

    public void Remove(RowAddress address, ReadOnlySpan<byte> fixedRow, IRowBlobReader blobReader)
    {
        ColumnValueKey key = this.EXTRACT_KEY(fixedRow, blobReader);
        this.REMOVE_BY_KEY(address, key);
    }

    public void Clear()
    {
        _uniqueMap.Clear();
        _multiMap.Clear();
    }

    private void INSERT_BY_KEY(RowAddress address, ColumnValueKey key)
    {
        if (_isUnique)
        {
            if (!_uniqueMap.TryAdd(key, address))
            {
                throw new DuplicateKeyException($"Duplicate value for unique index '{this.Schema.Name}'.");
            }

            return;
        }

        if (!_multiMap.TryGetValue(key, out HashSet<RowAddress>? set))
        {
            set = new HashSet<RowAddress>();
            _multiMap.Add(key, set);
        }

        _ = set.Add(address);
    }

    private void REMOVE_BY_KEY(RowAddress address, ColumnValueKey key)
    {
        if (_isUnique)
        {
            _ = _uniqueMap.Remove(key);
            return;
        }

        if (_multiMap.TryGetValue(key, out HashSet<RowAddress>? set))
        {
            _ = set.Remove(address);
            if (set.Count == 0)
            {
                _ = _multiMap.Remove(key);
            }
        }
    }

    private ColumnValueKey EXTRACT_KEY(ReadOnlySpan<byte> fixedRow, IRowBlobReader blobReader)
    {
        ReadOnlySpan<byte> slice = fixedRow.Slice(_column.FixedOffset, _column.FixedSize);
        if (!_column.IsVariableLength)
        {
            return ColumnValueKey.FromScalar(slice);
        }

        BlobHandle handle = new(
            BinaryPrimitives.ReadUInt32LittleEndian(slice[..4]),
            BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(4, 4)),
            BinaryPrimitives.ReadInt32LittleEndian(slice.Slice(8, 4)));

        ReadOnlySpan<byte> blob = blobReader.ReadBlob(handle);
        return ColumnValueKey.FromVariable(blob);
    }

    private readonly struct ColumnValueKey : IEquatable<ColumnValueKey>
    {
        private readonly ulong _scalarLo;
        private readonly ulong _scalarHi;
        private readonly byte[]? _bytes;
        private readonly int _length;
        private readonly int _hash;

        private ColumnValueKey(ulong scalarLo, ulong scalarHi, byte[]? bytes, int length, int hash)
        {
            _scalarLo = scalarLo;
            _scalarHi = scalarHi;
            _bytes = bytes;
            _length = length;
            _hash = hash;
        }

        public static ColumnValueKey FromScalar(ReadOnlySpan<byte> slice)
        {
            ulong lo = 0UL;
            ulong hi = 0UL;
            if (slice.Length <= 8)
            {
                Span<byte> tmp = stackalloc byte[8];
                slice.CopyTo(tmp);
                lo = BinaryPrimitives.ReadUInt64LittleEndian(tmp);
            }
            else
            {
                Span<byte> tmp = stackalloc byte[16];
                slice.CopyTo(tmp);
                lo = BinaryPrimitives.ReadUInt64LittleEndian(tmp[..8]);
                hi = BinaryPrimitives.ReadUInt64LittleEndian(tmp.Slice(8, 8));
            }

            int hash = unchecked((int)XxHash32.Compute(slice));
            return new ColumnValueKey(lo, hi, null, slice.Length, hash);
        }

        public static ColumnValueKey FromVariable(ReadOnlySpan<byte> blob)
        {
            if (blob.IsEmpty)
            {
                return new ColumnValueKey(0UL, 0UL, [], 0, 0);
            }

            int hash = unchecked((int)XxHash32.Compute(blob));
            return new ColumnValueKey(0UL, 0UL, blob.ToArray(), blob.Length, hash);
        }

        public bool Equals(ColumnValueKey other)
        {
            if (_hash != other._hash || _length != other._length)
            {
                return false;
            }

            if (_bytes is null && other._bytes is null)
            {
                return _scalarLo == other._scalarLo && _scalarHi == other._scalarHi;
            }

            if (_bytes is not null && other._bytes is not null)
            {
                return _bytes.AsSpan().SequenceEqual(other._bytes);
            }

            return false;
        }

        public override bool Equals(object? obj) => obj is ColumnValueKey other && this.Equals(other);

        public override int GetHashCode() => _hash;
    }
}
