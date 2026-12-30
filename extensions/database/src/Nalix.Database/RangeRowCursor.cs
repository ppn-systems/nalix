// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database;

/// <summary>
/// Zero-allocation stack enumerator yielding rows across an ordered index key range.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TColumn">The ordered key type.</typeparam>
public ref struct RangeRowCursor<TRow, TColumn>
    where TRow : struct
{
    private readonly List<DataPage<TRow>>? _pages;
    private readonly ITableStorage? _storage;
    private readonly uint _expectedVersion;
    private OrderedRangeAddressCursor<TColumn> _addressCursor;
    private TRow _current;

    internal RangeRowCursor(List<DataPage<TRow>> pages, ITableStorage storage, OrderedRangeAddressCursor<TColumn> addressCursor)
    {
        _pages = pages;
        _storage = storage;
        _expectedVersion = storage.MutationVersion;
        _addressCursor = addressCursor;
        _current = default;
    }

    /// <summary>
    /// Gets the row at the current cursor position.
    /// </summary>
    public readonly TRow Current => _current;

    /// <summary>
    /// Returns this cursor for <c>foreach</c> enumeration without heap allocation.
    /// </summary>
    /// <returns>This cursor.</returns>
    public readonly RangeRowCursor<TRow, TColumn> GetEnumerator() => this;

    /// <summary>
    /// Advances the cursor to the next matching row within the range.
    /// </summary>
    /// <returns><see langword="true"/> if a matching row was read; otherwise, <see langword="false"/>.</returns>
    public bool MoveNext()
    {
        if (_pages is null || _storage is null)
        {
            return false;
        }

        if (_expectedVersion != _storage.MutationVersion)
        {
            throw new InvalidOperationException("Collection was modified during cursor enumeration.");
        }

        while (_addressCursor.TryGetNext(out RowAddress addr))
        {
            if (_pages[(int)addr.PageId].TryGetRow(addr.SlotIndex, addr.Generation, out _current))
            {
                return true;
            }
        }

        return false;
    }
}
