// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Collections;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Queries;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Page-bounded bulk delete: matches are identified by address first, then deleted page by page so that a delete
/// spread over a large <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> table keeps near its memory budget
/// instead of holding every touched page until the commit.
/// </summary>
internal sealed partial class TableStorage<TKey, TRow>
{
    /// <summary>
    /// Appends the address of every live row that satisfies <paramref name="predicate"/> to <paramref name="addresses"/>,
    /// scanning page by page and evicting cold pages between pages while over the tiered budget.
    /// </summary>
    internal void CollectAddressesWhere<TState>(
        TState state,
        StatefulRowPredicate<TRow, TState> predicate,
        ref PooledValueBuffer<RowAddress> addresses)
    {
        for (int p = 0; p < _pages.Count; p++)
        {
            DataPage<TRow> page = _pages[p];
            if (page.LiveRowCount == 0)
            {
                continue;
            }

            page.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (page.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
            {
                if (page.TryGetRow(slotIndex, generation, out TRow row) && predicate(in row, state))
                {
                    RowAddress address = new(page.PageId, slotIndex, generation);
                    addresses.Add(in address);
                }
            }

            _tieredManager?.EvictIfOverBudget();
        }
    }

    /// <summary>Appends the addresses of all rows matching <paramref name="value"/> in <paramref name="index"/>; no page is loaded.</summary>
    internal void CollectIndexAddresses<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn value,
        ref PooledValueBuffer<RowAddress> addresses)
    {
        IndexAddressCursor cursor = this.GetTypedIndexByHandle(index).Seek(value);
        while (cursor.TryGetNext(out RowAddress address))
        {
            addresses.Add(in address);
        }
    }

    /// <summary>Appends the addresses of all rows inside an ordered index range; no page is loaded.</summary>
    internal void CollectRangeAddresses<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin,
        bool includeMax,
        ref PooledValueBuffer<RowAddress> addresses)
    {
        OrderedRangeAddressCursor<TColumn> cursor = this.GetOrderedIndexByHandle(index).SeekRange(minValue, maxValue, includeMin, includeMax);
        while (cursor.TryGetNext(out RowAddress address))
        {
            addresses.Add(in address);
        }
    }

    /// <summary>
    /// Deletes the rows at <paramref name="addresses"/> inside the active transaction, one page at a time. Addresses are
    /// processed in page order; once a page is finished, cold pages are evicted while the tiered budget is exceeded.
    /// Every deleted row is recorded in <paramref name="undoLog"/> and <paramref name="changeLog"/> (with a saved copy of the
    /// row), so a rollback restores them by address even when their page has been evicted in between.
    /// </summary>
    /// <returns>
    /// The number of addresses whose row is gone afterwards, including rows already removed earlier in this call by a
    /// cascading foreign key.
    /// </returns>
    internal int DeleteAddresses(Span<RowAddress> addresses, UndoLog undoLog, ChangeLog changeLog)
    {
        addresses.Sort(static (a, b) =>
        {
            int byPage = a.PageId.CompareTo(b.PageId);
            return byPage != 0 ? byPage : a.SlotIndex.CompareTo(b.SlotIndex);
        });

        int deleted = 0;
        uint currentPage = uint.MaxValue;
        for (int i = 0; i < addresses.Length; i++)
        {
            RowAddress address = addresses[i];
            if (address.PageId != currentPage)
            {
                if (currentPage != uint.MaxValue)
                {
                    _tieredManager?.EvictIfOverBudget();
                }

                currentPage = address.PageId;
            }

            if (!_pages[(int)address.PageId].TryGetRow(address.SlotIndex, address.Generation, out TRow row))
            {
                // Already removed by a cascade triggered earlier in this call.
                deleted++;
                continue;
            }

            TKey key = TRow.GetKey(in row);
            if (this.DeleteInternal(key, undoLog, changeLog, depth: 0) || !_primaryIndex.ContainsKey(key))
            {
                deleted++;
            }
        }

        return deleted;
    }
}
