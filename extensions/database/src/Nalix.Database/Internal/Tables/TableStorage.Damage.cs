// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Storage;

namespace Nalix.Database.Internal.Tables;

internal sealed partial class TableStorage<TKey, TRow>
{
    public void VerifyTieredIntegrity()
    {
        DatabasePageDamagedException? first = null;
        for (int p = 0; p < _pages.Count; p++)
        {
            try
            {
                _pages[p].VerifyEvictedBacking();
            }
            catch (DatabasePageDamagedException ex)
            {
                // Go on, so that DamagedPages is complete afterwards.
                first ??= ex;
            }
        }

        try
        {
            this.VerifyIndexBlocks();
        }
        catch (DatabasePageDamagedException ex)
        {
            first ??= ex;
        }

        if (first is not null)
        {
            throw first;
        }
    }

    public void RecheckDamage(uint? pageId)
    {
        try
        {
            if (pageId is null)
            {
                this.VerifyIndexBlocks();
            }
            else if (pageId < (uint)_pages.Count)
            {
                _pages[(int)pageId].VerifyEvictedBacking();
            }
        }
        catch (DatabasePageDamagedException)
        {
            // Recorded.
        }
    }

    public List<uint>? FindDamagedPages()
    {
        List<uint> damaged = [];
        for (int p = 0; p < _pages.Count; p++)
        {
            try
            {
                _pages[p].VerifyEvictedBacking();
            }
            catch (DatabasePageDamagedException)
            {
                damaged.Add((uint)p);
            }
        }

        if (damaged.Count > 0)
        {
            return damaged;
        }

        try
        {
            this.VerifyIndexBlocks();
            return null;
        }
        catch (DatabasePageDamagedException)
        {
            return damaged;
        }
    }

    public int DiscardPages(List<uint> damagedPages)
    {
        int discarded = 0;
        for (int i = 0; i < damagedPages.Count; i++)
        {
            discarded += _pages[(int)damagedPages[i]].DiscardEvictedRows();
            this.MarkPageHasFreeSlot(damagedPages[i]);
        }

        // An index finds an entry by the values of its row, and the rows are gone.
        _primaryIndex.Clear();
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].Clear();
        }

        for (int p = 0; p < _pages.Count; p++)
        {
            this.IndexPageRows(_pages[p]);
        }

        _ = unchecked(_mutationVersion++);
        return discarded;
    }

    private void VerifyIndexBlocks()
    {
        _primaryIndex.VerifyDiskBlocks();
        for (int i = 0; i < _secondaryIndexes.Length; i++)
        {
            _secondaryIndexes[i].VerifyDiskBlocks();
        }
    }

    private SnapshotDiskBlockReader CreateIndexBlockReader(SnapshotPageSource source)
        => new(source, _tieredManager!, cause => this.RecordDamage(null, cause));

    /// <summary>
    /// Records a block that cannot be read from the snapshot and returns the exception that describes it.
    /// </summary>
    /// <remarks>Runs under the gate of the page, so it reads the index without the cache, whose trim takes such a gate.</remarks>
    private DatabasePageDamagedException RecordDamage(uint? pageId, Exception cause)
    {
        DamagedPageRegistry registry = _tieredManager!.DamagedPages;
        if (!registry.TryGet(this.Schema.Id, pageId, out DatabaseDamagedPage? page))
        {
            object? lowest = null;
            object? highest = null;
            if (pageId is { } id && _primaryIndex.TryGetKeyRangeOfPage(id, out TKey lowestKey, out TKey highestKey))
            {
                lowest = lowestKey;
                highest = highestKey;
            }

            page = registry.Add(this.Schema.Id, new DatabaseDamagedPage
            {
                Table = this.Schema.Name,
                PageId = pageId,
                RowCount = pageId is { } p ? _pages[(int)p].LiveRowCount : 0,
                LowestKey = lowest,
                HighestKey = highest,
                DetectedAt = registry.GetDetectionTime(this.Schema.Id, pageId),
                Reason = cause.Message
            });
        }

        return new DatabasePageDamagedException(page, cause);
    }
}
