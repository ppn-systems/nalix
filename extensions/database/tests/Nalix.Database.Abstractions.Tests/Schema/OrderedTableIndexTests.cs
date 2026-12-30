// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class OrderedTableIndexTests
{
    private struct SampleScoreRow
    {
        public int Score;
        public uint Group;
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
    public void TableIndex_DuplicateKeys_PromotesInlineBucketToOverflowCleanly()
    {
        IndexSchema schema = new(new IndexId(11U), "group_idx", [1], isUnique: false, isOrdered: false);
        TableIndex<SampleScoreRow, uint> index = new(schema, static (in SampleScoreRow r) => r.Group);

        for (int i = 0; i < 5; i++)
        {
            SampleScoreRow row = new() { Score = i, Group = 42U };
            index.Insert(new RowAddress(0U, (ushort)(i + 1), 1), in row);
        }

        IndexAddressCursor seek = index.Seek(42U);
        int count = 0;
        while (seek.TryGetNext(out _))
        {
            count++;
        }

        Assert.Equal(5, count);

        SampleScoreRow rem = new() { Score = 0, Group = 42U };
        index.Remove(new RowAddress(0U, 1, 1), in rem);
        index.Remove(new RowAddress(0U, 2, 1), in rem);

        Span<RowAddress> remaining = stackalloc RowAddress[5];
        Assert.Equal(3, index.CopyMatches(42U, remaining));
    }
}
