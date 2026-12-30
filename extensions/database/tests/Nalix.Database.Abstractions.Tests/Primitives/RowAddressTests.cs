// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Tests.Primitives;

public sealed class RowAddressTests
{
    [Fact]
    public void Ctor_WithComponents_PreservesValues()
    {
        RowAddress address = new(pageId: 12U, slotIndex: 45, generation: 3);

        Assert.Equal(12U, address.PageId);
        Assert.Equal((ushort)45, address.SlotIndex);
        Assert.Equal((ushort)3, address.Generation);
        Assert.False(address.IsNull);
    }

    [Fact]
    public void IsNull_WhenDefault_ReturnsTrue()
    {
        RowAddress address = RowAddress.Null;

        Assert.True(address.IsNull);
    }

    [Fact]
    public void Equals_WhenAddressesMatch_ReturnsTrue()
    {
        RowAddress left = new(pageId: 4U, slotIndex: 9, generation: 1);
        RowAddress right = new(pageId: 4U, slotIndex: 9, generation: 1);

        Assert.True(left == right);
        Assert.Equal(left, right);
    }
}
