// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class OrderedTableIndexTests
{
    private readonly struct SampleScoreRow
    {
        public int Score { get; init; }
        public uint Group { get; init; }
    }

    private readonly struct SampleNameRow
    {
        public string? Name { get; init; }
    }

    [Fact]
    public void InsertDeleteSeekRangeAndCopyTop_AcrossLeafSplits_MaintainsSortedOrder()
    {
        IndexSchema schema = new(new IndexId(10U), "score_idx", [0], isUnique: false, isOrdered: true);
        OrderedTableIndex<SampleScoreRow, int> index = new(schema, static (in SampleScoreRow r) => r.Score);

        Random rng = new(20260101);
        int[] values = new int[1000];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = i;
        }

        for (int i = values.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }

        for (int i = 0; i < values.Length; i++)
        {
            RowAddress addr = new(0U, (ushort)(i + 1), 1);
            SampleScoreRow row = new() { Score = values[i], Group = 1U };
            index.Insert(addr, in row);
        }

        // Delete even values to exercise leaf shrinking and entry removal
        for (int i = 0; i < values.Length; i++)
        {
            if ((values[i] & 1) == 0)
            {
                RowAddress addr = new(0U, (ushort)(i + 1), 1);
                SampleScoreRow row = new() { Score = values[i], Group = 1U };
                index.Remove(addr, in row);
            }
        }

        // Range [101, 110) => 101, 103, 105, 107, 109 (5 items)
        OrderedRangeAddressCursor<int> cursor = index.SeekRange(101, 110, includeMin: true, includeMax: false);
        int rangeCount = 0;
        while (cursor.TryGetNext(out _))
        {
            rangeCount++;
        }

        Assert.Equal(5, rangeCount);

        Span<RowAddress> top5 = stackalloc RowAddress[5];
        int topCount = index.CopyTop(top5, descending: true);
        Assert.Equal(5, topCount);

        Span<RowAddress> bottom3 = stackalloc RowAddress[3];
        int bottomCount = index.CopyTop(bottom3, descending: false);
        Assert.Equal(3, bottomCount);
    }

    [Fact]
    public void CopyTop_WithNullStringKeys_OrdersNullFirstAscendingAndLastDescending()
    {
        IndexSchema schema = new(new IndexId(14U), "name_idx", [0], isUnique: false, isOrdered: true);
        OrderedTableIndex<SampleNameRow, string?> index = new(schema, static (in SampleNameRow r) => r.Name);

        RowAddress addrAlpha = new(1U, 1, 1);
        RowAddress addrZeta = new(2U, 2, 1);
        RowAddress addrNull = new(3U, 3, 1);

        SampleNameRow rowAlpha = new() { Name = "alpha" };
        SampleNameRow rowZeta = new() { Name = "zeta" };
        SampleNameRow rowNull = new() { Name = null };

        index.Insert(addrZeta, in rowZeta);
        index.Insert(addrNull, in rowNull);
        index.Insert(addrAlpha, in rowAlpha);

        Span<RowAddress> asc = stackalloc RowAddress[3];
        int ascCount = index.CopyTop(asc, descending: false);
        Assert.Equal(3, ascCount);
        Assert.Equal(addrNull, asc[0]);
        Assert.Equal(addrAlpha, asc[1]);
        Assert.Equal(addrZeta, asc[2]);

        Span<RowAddress> desc = stackalloc RowAddress[3];
        int descCount = index.CopyTop(desc, descending: true);
        Assert.Equal(3, descCount);
        Assert.Equal(addrZeta, desc[0]);
        Assert.Equal(addrAlpha, desc[1]);
        Assert.Equal(addrNull, desc[2]);
    }

    [Fact]
    public void Remove_WithStaleRowAddressOnUniqueIndexes_PreservesLiveMapping()
    {
        IndexSchema hashSchema = new(new IndexId(15U), "unique_hash_name_idx", [0], isUnique: true, isOrdered: false);
        TableIndex<SampleNameRow, string?> hashIndex = new(hashSchema, static (in SampleNameRow r) => r.Name);

        IndexSchema orderedSchema = new(new IndexId(16U), "unique_ordered_name_idx", [0], isUnique: true, isOrdered: true);
        OrderedTableIndex<SampleNameRow, string?> orderedIndex = new(orderedSchema, static (in SampleNameRow r) => r.Name);

        RowAddress liveAddr = new(1U, 1, 1);
        RowAddress liveNullAddr = new(1U, 2, 1);
        RowAddress staleAddr = new(9U, 9, 1);

        SampleNameRow liveRow = new() { Name = "alice" };
        SampleNameRow liveNullRow = new() { Name = null };

        hashIndex.Insert(liveAddr, in liveRow);
        hashIndex.Insert(liveNullAddr, in liveNullRow);
        hashIndex.Remove(staleAddr, in liveRow);
        hashIndex.Remove(staleAddr, in liveNullRow);

        Assert.True(hashIndex.TryFindUnique("alice", out RowAddress foundHash));
        Assert.Equal(liveAddr, foundHash);
        Assert.True(hashIndex.TryFindUnique(null, out RowAddress foundHashNull));
        Assert.Equal(liveNullAddr, foundHashNull);

        orderedIndex.Insert(liveAddr, in liveRow);
        orderedIndex.Insert(liveNullAddr, in liveNullRow);
        orderedIndex.Remove(staleAddr, in liveRow);
        orderedIndex.Remove(staleAddr, in liveNullRow);

        Assert.True(orderedIndex.TryFindUnique("alice", out RowAddress foundOrdered));
        Assert.Equal(liveAddr, foundOrdered);
        Assert.True(orderedIndex.TryFindUnique(null, out RowAddress foundOrderedNull));
        Assert.Equal(liveNullAddr, foundOrderedNull);
    }
}
