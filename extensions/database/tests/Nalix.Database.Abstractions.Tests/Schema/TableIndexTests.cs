// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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
}
