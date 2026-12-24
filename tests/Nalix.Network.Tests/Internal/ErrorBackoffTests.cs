// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Nalix.Network.Internal;
using Xunit;

namespace Nalix.Network.Tests.Internal;

public sealed class ErrorBackoffTests
{
    [Fact]
    public void RecordFailure_WhenFailuresRepeat_GrowsByTenMillisecondsUpToOneSecond()
    {
        ErrorBackoff backoff = new();

        int[] delays = [.. Enumerable.Range(0, 102).Select(_ => backoff.RecordFailure())];

        delays.Should().Equal(Enumerable.Range(1, 102).Select(static n => n <= 100 ? n * 10 : 1000));
    }

    [Fact]
    public void Reset_AfterFailures_StartsAtTheShortestDelayAgain()
    {
        ErrorBackoff backoff = new();
        for (int i = 0; i < 7; i++)
        {
            _ = backoff.RecordFailure();
        }

        backoff.Reset();

        backoff.Failures.Should().Be(0);
        backoff.RecordFailure().Should().Be(10);
    }

    [Fact]
    public void IsReportDue_WhenFailuresRepeat_IsTrueAtPowersOfTwo()
    {
        ErrorBackoff backoff = new();
        List<int> reported = [];

        for (int i = 0; i < 9; i++)
        {
            _ = backoff.RecordFailure();
            if (backoff.IsReportDue)
            {
                reported.Add(backoff.Failures);
            }
        }

        reported.Should().Equal(1, 2, 4, 8);
    }

    [Fact]
    public void RecordFailure_WhenCountIsAtItsLimit_StaysAtTheLongestDelay()
    {
        ErrorBackoff backoff = new();
        typeof(ErrorBackoff).GetField("_failures", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(backoff, int.MaxValue - 1);

        int[] delays = [backoff.RecordFailure(), backoff.RecordFailure(), backoff.RecordFailure()];

        delays.Should().Equal(1000, 1000, 1000);
        backoff.Failures.Should().Be(int.MaxValue);
        backoff.IsReportDue.Should().BeFalse();
    }
}
