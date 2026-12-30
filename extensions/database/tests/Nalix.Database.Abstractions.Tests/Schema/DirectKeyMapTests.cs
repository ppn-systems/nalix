// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class DirectKeyMapTests
{
    [Fact]
    public void TryAdd_WithDenseIntegerKeys_ResolvesViaDirectPages()
    {
        DirectKeyMap<ulong> map = new();

        for (ulong id = 1UL; id <= 2500UL; id++)
        {
            Assert.True(map.TryAdd(id, new RowAddress((uint)(id >> 10), (ushort)(id & 0x3FF), 1)));
        }

        Assert.Equal(2500, map.Count);
        Assert.Equal(3, map.AllocatedDirectPageCount);
        Assert.False(map.TryAdd(42UL, new RowAddress(0U, 0, 1)));

        for (ulong id = 1UL; id <= 2500UL; id++)
        {
            Assert.True(map.TryGetValue(id, out RowAddress addr));
            Assert.Equal((ushort)(id & 0x3FF), addr.SlotIndex);
        }
    }

    [Fact]
    public void Remove_AcrossMonotonicSlidingQueue_ReclaimsAllEmptyDirectPages()
    {
        DirectKeyMap<ulong> map = new();

        for (ulong id = 1UL; id <= 25_000UL; id++)
        {
            Assert.True(map.TryAdd(id, new RowAddress(0U, (ushort)(id & 0xFF), 1)));
            if (id > 2048UL)
            {
                Assert.True(map.Remove(id - 2048UL));
            }
        }

        for (ulong id = 25_000UL - 2047UL; id <= 25_000UL; id++)
        {
            Assert.True(map.Remove(id));
        }

        Assert.Equal(0, map.Count);
        Assert.Equal(0, map.AllocatedDirectPageCount);
    }

    [Fact]
    public void TryGetValue_WithNegativeLargeAndSlidingWindowKeys_PreservesCrossTierConsistency()
    {
        DirectKeyMap<long> map = new();

        Assert.True(map.TryAdd(100_000_000L, new RowAddress(1U, 1, 1)));
        Assert.True(map.TryAdd(-50L, new RowAddress(2U, 2, 1)));
        Assert.True(map.TryAdd(long.MaxValue, new RowAddress(3U, 3, 1)));
        Assert.True(map.TryAdd(50_000_000L, new RowAddress(4U, 4, 1)));

        Assert.True(map.TryGetValue(100_000_000L, out RowAddress a1));
        Assert.Equal(1U, a1.PageId);
        Assert.True(map.TryGetValue(-50L, out RowAddress a2));
        Assert.Equal(2U, a2.PageId);
        Assert.True(map.TryGetValue(long.MaxValue, out RowAddress a3));
        Assert.Equal(3U, a3.PageId);
        Assert.True(map.TryGetValue(50_000_000L, out RowAddress a4));
        Assert.Equal(4U, a4.PageId);

        Assert.True(map.Remove(-50L));
        Assert.True(map.Remove(long.MaxValue));
        Assert.Equal(2, map.Count);
    }
}
