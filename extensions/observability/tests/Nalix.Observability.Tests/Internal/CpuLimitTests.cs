// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Observability.Internal;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal;

/// <summary>
/// Verifies how <see cref="CpuLimit"/> combines the processors with a CPU quota.
/// </summary>
public sealed class CpuLimitTests
{
    [Theory]
    [InlineData(4, 0.5, 0.5)]
    [InlineData(4, 2.5, 2.5)]
    [InlineData(2, 8.0, 2.0)]
    [InlineData(3, null, 3.0)]
    public void Cores_WithAQuota_IsTheSmallerOfBoth(int processors, double? quota, double expected)
        => Assert.Equal(expected, new CpuLimit(processors, () => quota, new ManualClock()).Cores);

    [Fact]
    public void Cores_WhenTheQuotaChanges_ReadsItAgainAfterAMinute()
    {
        ManualClock clock = new();
        double quota = 1;
        int reads = 0;
        CpuLimit limit = new(4, () =>
        {
            reads++;
            return quota;
        }, clock);
        quota = 2;

        clock.Advance(TimeSpan.FromSeconds(59));
        double early = limit.Cores;
        clock.Advance(TimeSpan.FromSeconds(1));
        double late = limit.Cores;
        _ = limit.Cores;

        Assert.Equal(1, early);
        Assert.Equal(2, late);
        Assert.Equal(2, reads);
    }
}
