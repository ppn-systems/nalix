// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database;

/// <summary>
/// Zero-allocation stack enumerator yielding rows matching a secondary index point lookup.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
public ref struct IndexRowCursor<TRow>
    where TRow : struct
{
    private readonly List<DataPage<TRow>>? _pages;
    private readonly ITableStorage? _storage;
    private readonly uint _expectedVersion;
    private IndexAddressCursor _addressCursor;
    private TRow _current;

    internal IndexRowCursor(List<DataPage<TRow>> pages, ITableStorage storage, IndexAddressCursor addressCursor)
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
    public readonly IndexRowCursor<TRow> GetEnumerator() => this;

    /// <summary>
    /// Advances the cursor to the next matching row.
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
