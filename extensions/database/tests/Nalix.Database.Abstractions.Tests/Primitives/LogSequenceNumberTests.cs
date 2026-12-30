// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Tests.Primitives;

public sealed class LogSequenceNumberTests
{
    [Fact]
    public void Next_FromZero_ReturnsOne()
    {
        LogSequenceNumber next = LogSequenceNumber.Zero.Next();

        Assert.Equal(1UL, next.Value);
    }

    [Fact]
    public void CompareTo_WhenGreater_ReturnsPositive()
    {
        LogSequenceNumber smaller = new(10UL);
        LogSequenceNumber larger = new(25UL);

        Assert.True(larger > smaller);
        Assert.True(larger.CompareTo(smaller) > 0);
    }
}
