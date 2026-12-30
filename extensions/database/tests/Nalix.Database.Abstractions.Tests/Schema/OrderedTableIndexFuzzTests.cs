// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class OrderedTableIndexFuzzTests
{
    private readonly struct FuzzRow(int? key, int payload)
    {
        public readonly int? Key = key;
        public readonly int Payload = payload;
    }

    [Fact]
    public void Fuzz_WithRandomizedInsertsUpdatesDeletesNullsAndRanges_MatchesSortedOracle()
    {
        IndexSchema schema = new(new IndexId(100U), "fuzz_key_idx", [0], isUnique: false, isOrdered: true);
        OrderedTableIndex<FuzzRow, int?> index = new(schema, static (in FuzzRow r) => r.Key);
        Dictionary<RowAddress, FuzzRow> oracle = new();
        List<RowAddress> liveAddresses = [];

        Random rng = new(20261230);
        uint nextSlot = 1U;

        for (int step = 0; step < 2500; step++)
        {
            int op = rng.Next(100);
            if (op < 45 || liveAddresses.Count == 0)
            {
                RowAddress addr = new(nextSlot >> 8, (ushort)(nextSlot & 0xFF), 1);
                nextSlot++;
                int? key = rng.Next(10) == 0 ? null : rng.Next(-60, 61);
                FuzzRow row = new(key, step);

                index.Insert(addr, in row);
                oracle[addr] = row;
                liveAddresses.Add(addr);
            }
            else if (op < 75)
            {
                int pick = rng.Next(liveAddresses.Count);
                RowAddress addr = liveAddresses[pick];
                FuzzRow oldRow = oracle[addr];
                int? newKey = rng.Next(10) == 0 ? null : rng.Next(-60, 61);
                FuzzRow newRow = new(newKey, step);

                index.Update(addr, in oldRow, in newRow);
                oracle[addr] = newRow;
            }
            else
            {
                int pick = rng.Next(liveAddresses.Count);
                RowAddress addr = liveAddresses[pick];
                FuzzRow oldRow = oracle[addr];

                index.Remove(addr, in oldRow);
                _ = oracle.Remove(addr);
                liveAddresses.RemoveAt(pick);
            }

            if ((step % 50) == 0)
            {
                AssertRangeMatchesOracle(index, oracle, rng.Next(-70, 30), rng.Next(-20, 70), includeMin: true, includeMax: true);
                AssertRangeMatchesOracle(index, oracle, rng.Next(-70, 30), rng.Next(-20, 70), includeMin: false, includeMax: true);
                AssertRangeMatchesOracle(index, oracle, rng.Next(-70, 30), rng.Next(-20, 70), includeMin: true, includeMax: false);
                AssertRangeMatchesOracle(index, oracle, rng.Next(-70, 30), rng.Next(-20, 70), includeMin: false, includeMax: false);
                AssertRangeMatchesOracle(index, oracle, 40, -10, includeMin: true, includeMax: true);
            }
        }

        // Verify null bucket matches oracle
        HashSet<RowAddress> oracleNulls = [];
        foreach (KeyValuePair<RowAddress, FuzzRow> kv in oracle)
        {
            if (!kv.Value.Key.HasValue)
            {
                _ = oracleNulls.Add(kv.Key);
            }
        }

        HashSet<RowAddress> indexNulls = [];
        IndexAddressCursor nullCursor = index.Seek(null);
        while (nullCursor.TryGetNext(out RowAddress nullAddr))
        {
            _ = indexNulls.Add(nullAddr);
        }

        Assert.Equal(oracleNulls, indexNulls);

        // Verify CopyTop ascending & descending counts
        Span<RowAddress> topBuf = new RowAddress[15];
        int expectedNonNull = oracle.Count - oracleNulls.Count;
        Assert.Equal(Math.Min(15, expectedNonNull), index.CopyTop(topBuf, descending: true));
        Assert.Equal(Math.Min(15, expectedNonNull), index.CopyTop(topBuf, descending: false));
    }

    [Fact]
    public void ValidateUpdate_WhenNewUniqueKeyCollidesWithExistingRow_ThrowsDuplicateKeyException()
    {
        IndexSchema schema = new(new IndexId(101U), "uniq_ordered", [0], isUnique: true, isOrdered: true);
        OrderedTableIndex<FuzzRow, int> index = new(schema, static (in FuzzRow r) => r.Payload);

        FuzzRow r1 = new(1, 100);
        FuzzRow r2 = new(2, 200);
        index.Insert(new RowAddress(0U, 1, 1), in r1);
        index.Insert(new RowAddress(0U, 2, 1), in r2);

        FuzzRow r1Colliding = new(1, 200);
        _ = Assert.Throws<DuplicateKeyException>(() => index.ValidateUpdate(in r1, in r1Colliding));
    }

    private static void AssertRangeMatchesOracle(
        OrderedTableIndex<FuzzRow, int?> index,
        Dictionary<RowAddress, FuzzRow> oracle,
        int min,
        int max,
        bool includeMin,
        bool includeMax)
    {
        List<RowAddress> expected = [];
        foreach (KeyValuePair<RowAddress, FuzzRow> kv in oracle)
        {
            if (!kv.Value.Key.HasValue)
            {
                continue;
            }

            int k = kv.Value.Key.Value;
            bool minOk = includeMin ? k >= min : k > min;
            bool maxOk = includeMax ? k <= max : k < max;
            if (minOk && maxOk)
            {
                expected.Add(kv.Key);
            }
        }

        List<RowAddress> actual = [];
        OrderedRangeAddressCursor<int?> cursor = index.SeekRange(min, max, includeMin, includeMax);
        while (cursor.TryGetNext(out RowAddress addr))
        {
            actual.Add(addr);
        }

        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(new HashSet<RowAddress>(expected), new HashSet<RowAddress>(actual));
    }
}
