// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class TableIndexTests
{
    private readonly struct SampleScoreRow(int score, uint group)
    {
        public readonly int Score = score;
        public readonly uint Group = group;
    }

    [Fact]
    public void Insert_WithDuplicateKeys_PromotesInlineBucketToOverflow()
    {
        IndexSchema schema = new(new IndexId(11U), "group_idx", [1], isUnique: false, isOrdered: false);
        TableIndex<SampleScoreRow, uint> index = new(schema, static (in SampleScoreRow r) => r.Group);

        for (int i = 0; i < 5; i++)
        {
            SampleScoreRow row = new(i, 42U);
            index.Insert(new RowAddress(0U, (ushort)(i + 1), 1), in row);
        }

        IndexAddressCursor seek = index.Seek(42U);
        int count = 0;
        while (seek.TryGetNext(out _))
        {
            count++;
        }

        Assert.Equal(5, count);

        SampleScoreRow rem = new(0, 42U);
        index.Remove(new RowAddress(0U, 1, 1), in rem);
        index.Remove(new RowAddress(0U, 2, 1), in rem);

        Span<RowAddress> remaining = stackalloc RowAddress[5];
        Assert.Equal(3, index.CopyMatches(42U, remaining));
    }

    [Fact]
    public void Update_WithUniqueAndNonUniqueKeys_MaintainsMappingsAndRejectsDuplicates()
    {
        IndexSchema uniqueSchema = new(new IndexId(12U), "unique_group_idx", [1], isUnique: true, isOrdered: false);
        TableIndex<SampleScoreRow, uint> uniqueIndex = new(uniqueSchema, static (in SampleScoreRow r) => r.Group);

        SampleScoreRow r1 = new(1, 10U);
        SampleScoreRow r2 = new(2, 20U);
        RowAddress a1 = new(0U, 1, 1);
        RowAddress a2 = new(0U, 2, 1);

        uniqueIndex.Insert(a1, in r1);
        uniqueIndex.Insert(a2, in r2);

        SampleScoreRow r1Colliding = new(1, 20U);
        _ = Assert.Throws<DuplicateKeyException>(() => uniqueIndex.ValidateUpdate(in r1, in r1Colliding));

        SampleScoreRow r1Updated = new(1, 30U);
        uniqueIndex.ValidateUpdate(in r1, in r1Updated);
        uniqueIndex.Update(a1, in r1, in r1Updated);

        Assert.False(uniqueIndex.TryFindUnique(10U, out _));
        Assert.True(uniqueIndex.TryFindUnique(30U, out RowAddress moved));
        Assert.Equal(a1, moved);
    }

    [Fact]
    public void Clear_AfterInsertingKeysAndNulls_RemovesAllEntries()
    {
        IndexSchema schema = new(new IndexId(13U), "clear_idx", [1], isUnique: false, isOrdered: false);
        TableIndex<SampleScoreRow, uint> index = new(schema, static (in SampleScoreRow r) => r.Group);

        SampleScoreRow row = new(1, 55U);
        index.Insert(new RowAddress(0U, 1, 1), in row);
        index.Clear();

        Span<RowAddress> matches = stackalloc RowAddress[2];
        Assert.Equal(0, index.CopyMatches(55U, matches));
        Assert.False(index.Seek(55U).TryGetNext(out _));
    }
}
