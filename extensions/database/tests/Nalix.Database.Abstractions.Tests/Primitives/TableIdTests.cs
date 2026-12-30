// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Tests.Primitives;

public sealed class TableIdTests
{
    [Fact]
    public void Equals_WithMatchingAndDifferentIds_ReturnsExpectedResult()
    {
        TableId a = new(42U);
        TableId b = new(42U);
        TableId c = new(99U);

        Assert.Equal(a, b);
        Assert.True(a == b);
        Assert.True(a != c);
        Assert.NotEqual(a, c);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal("42", a.ToString());
    }

    [Fact]
    public void CompareTo_WithOrderedIds_OrdersAscending()
    {
        TableId low = new(1U);
        TableId high = new(10U);

        Assert.True(low < high);
        Assert.True(high > low);
        Assert.True(low.CompareTo(high) < 0);
        Assert.True(high.CompareTo(low) > 0);
        Assert.Equal(0, low.CompareTo(new TableId(1U)));
    }
}
