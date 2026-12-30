// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database;

/// <summary>
/// Zero-allocation stack enumerator scanning all live rows in a registered table.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
public ref struct TableRowCursor<TRow>
    where TRow : struct
{
    private readonly List<DataPage<TRow>>? _pages;
    private readonly ITableStorage? _storage;
    private readonly uint _expectedVersion;
    private int _pageIndex;
    private int _wordIndex;
    private ulong _currentWord;
    private bool _pageInitialized;
    private TRow _current;

    internal TableRowCursor(List<DataPage<TRow>> pages, ITableStorage storage)
    {
        _pages = pages;
        _storage = storage;
        _expectedVersion = storage.MutationVersion;
        _pageIndex = 0;
        _wordIndex = 0;
        _currentWord = 0UL;
        _pageInitialized = false;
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
    public readonly TableRowCursor<TRow> GetEnumerator() => this;

    /// <summary>
    /// Advances the cursor to the next live row.
    /// </summary>
    /// <returns><see langword="true"/> if a live row was read; otherwise, <see langword="false"/>.</returns>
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

        while (_pageIndex < _pages.Count)
        {
            DataPage<TRow> page = _pages[_pageIndex];
            if (!_pageInitialized)
            {
                page.BeginLiveEnumeration(out _wordIndex, out _currentWord);
                _pageInitialized = true;
            }

            while (page.TryGetNextLiveSlot(ref _wordIndex, ref _currentWord, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetRow(slotIndex, generation, out _current))
                {
                    return true;
                }
            }

            _pageIndex++;
            _pageInitialized = false;
        }

        return false;
    }
}
