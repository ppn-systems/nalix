// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Contracts.Replication;

namespace Nalix.Database.Contracts.Tests.Replication;

public sealed class SubscriptionIdTests
{
    [Fact]
    public void Equals_WhenValuesMatch_ReturnsTrue()
    {
        SubscriptionId left = new(42U);
        SubscriptionId right = new(42U);

        Assert.True(left == right);
        Assert.Equal(42U, left.Value);
    }
}
