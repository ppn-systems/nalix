// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Framework.Tasks;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed class ConcurrencyAdjustmentPolicyTests
{
    private const double High = 90.0;
    private const double Steady = 50.0;
    private const double Low = 5.0;

    [Theory]
    [InlineData(High, 3)]
    [InlineData(Low, 5)]
    public void NextLimit_WhenReadingsStayPastThreshold_MovesOneStepPerFullStreak(double usage, int expected)
    {
        ConcurrencyAdjustmentPolicy policy = CreatePolicy();

        Assert.Equal(4, policy.NextLimit(usage, currentLimit: 4, maxLimit: 8));
        Assert.Equal(expected, policy.NextLimit(usage, currentLimit: 4, maxLimit: 8));
        Assert.Equal(expected, policy.NextLimit(usage, currentLimit: expected, maxLimit: 8));
    }

    [Theory]
    [InlineData(Steady)]
    [InlineData(Low)]
    public void NextLimit_WhenStreakIsInterrupted_StartsCountingAgain(double interruption)
    {
        ConcurrencyAdjustmentPolicy policy = CreatePolicy();

        _ = policy.NextLimit(High, currentLimit: 4, maxLimit: 8);
        _ = policy.NextLimit(interruption, currentLimit: 4, maxLimit: 8);

        Assert.Equal(4, policy.NextLimit(High, currentLimit: 4, maxLimit: 8));
    }

    [Theory]
    [InlineData(High, 1)]
    [InlineData(Low, 8)]
    public void NextLimit_WhenLimitIsAtItsBound_KeepsIt(double usage, int limit)
    {
        ConcurrencyAdjustmentPolicy policy = CreatePolicy();

        _ = policy.NextLimit(usage, limit, maxLimit: 8);

        Assert.Equal(limit, policy.NextLimit(usage, limit, maxLimit: 8));
    }

    private static ConcurrencyAdjustmentPolicy CreatePolicy() => new(highThreshold: 80.0, lowThreshold: 40.0, requiredStreak: 2);
}
