// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Tests.Primitives;

public sealed class IndexIdTests
{
    [Fact]
    public void Equals_WithMatchingAndDifferentIds_ReturnsExpectedResult()
    {
        IndexId a = new(7U);
        IndexId b = new(7U);
        IndexId c = new(8U);

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.True(a != c);
        Assert.NotEqual(a, c);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal("7", a.ToString());
    }

    [Fact]
    public void CompareTo_WithOrderedIds_OrdersAscending()
    {
        IndexId low = new(2U);
        IndexId high = new(20U);

        Assert.True(low < high);
        Assert.True(high > low);
        Assert.True(low.CompareTo(high) < 0);
        Assert.True(high.CompareTo(low) > 0);
        Assert.Equal(0, low.CompareTo(new IndexId(2U)));
    }
}
