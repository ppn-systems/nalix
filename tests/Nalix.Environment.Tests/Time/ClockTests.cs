// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Environment.Tests.TestSupport;
using Nalix.Environment.Time;
using Xunit;

namespace Nalix.Environment.Tests.Time;

[Collection(ClockCollection.Name)]
public sealed class ClockTests
{
    [Fact]
    public void UnixSecondsNow_WhenCalled_MatchesUtcWindow()
    {
        DateTime before = DateTime.UtcNow;
        long unix = Clock.UnixSecondsNow();
        DateTime after = DateTime.UtcNow;

        long minExpected = (long)(before - DateTime.UnixEpoch).TotalSeconds - 1;
        long maxExpected = (long)(after - DateTime.UnixEpoch).TotalSeconds + 1;

        Assert.InRange(unix, minExpected, maxExpected);
    }

    [Fact]
    public void UnixMillisecondsNow_WhenCalled_MatchesUtcWindow()
    {
        DateTime before = DateTime.UtcNow;
        long unix = Clock.UnixMillisecondsNow();
        DateTime after = DateTime.UtcNow;

        long minExpected = (long)(before - DateTime.UnixEpoch).TotalMilliseconds - 2500;
        long maxExpected = (long)(after - DateTime.UnixEpoch).TotalMilliseconds + 3000;

        Assert.InRange(unix, minExpected, maxExpected);
    }

    [Fact]
    public void UnixMicrosecondsNow_WhenCalled_MatchesUtcWindow()
    {
        DateTime before = DateTime.UtcNow;
        long unix = Clock.UnixMicrosecondsNow();
        DateTime after = DateTime.UtcNow;

        long minExpected = ((before - DateTime.UnixEpoch).Ticks / 10) - 50_000;
        long maxExpected = ((after - DateTime.UnixEpoch).Ticks / 10) + 50_000;

        Assert.InRange(unix, minExpected, maxExpected);
    }

    [Fact]
    public void UnixTicksNow_WhenCalled_MatchesUtcWindow()
    {
        DateTime before = DateTime.UtcNow;
        long unix = Clock.UnixTicksNow();
        DateTime after = DateTime.UtcNow;

        long minExpected = (before - DateTime.UnixEpoch).Ticks - 500_000;
        long maxExpected = (after - DateTime.UnixEpoch).Ticks + 500_000;

        Assert.InRange(unix, minExpected, maxExpected);
    }

    [Fact]
    public void NowUtc_WhenReadSequentially_IsNonDecreasing()
    {
        DateTime first = Clock.NowUtc();
        DateTime second = Clock.NowUtc();
        DateTime third = Clock.NowUtc();

        Assert.True(second >= first);
        Assert.True(third >= second);
    }

    [Fact]
    public void SynchronizeTime_WithCustomTimeProvider_UpdatesOffsetAndResetsCleanly()
    {
        try
        {
            Clock.ResetSynchronization();
            Assert.Equal(TimeSpan.Zero, Clock.SynchronizationOffset);
            Assert.Equal(0.0, Clock.SynchronizationOffsetMilliseconds);

            TimeSpan fiveSeconds = TimeSpan.FromSeconds(5);
            Clock.ApplyOffset(fiveSeconds);
            Assert.Equal(fiveSeconds, Clock.SynchronizationOffset);
            Assert.Equal(5000.0, Clock.SynchronizationOffsetMilliseconds, 1);

            TimeSpan delta = Clock.TimeProvider.GetUtcNow().UtcDateTime - DateTime.UtcNow;
            Assert.True(delta >= TimeSpan.FromSeconds(4) && delta <= TimeSpan.FromSeconds(6));

            Clock.NudgeOffset(TimeSpan.FromSeconds(2));
            Assert.Equal(TimeSpan.FromSeconds(7), Clock.SynchronizationOffset);

            DateTime targetUtc = DateTime.UtcNow.AddSeconds(30);
            Clock.Synchronize(targetUtc);
            Assert.InRange(Clock.SynchronizationOffset.TotalSeconds, 28.0, 32.0);
        }
        finally
        {
            Clock.ResetSynchronization();
        }

        Assert.Equal(TimeSpan.Zero, Clock.SynchronizationOffset);
    }

    [Fact]
    public void ApplyOffset_WhenOutOfDateTimeRange_ThrowsAndDoesNotPoisonNowUtc()
    {
        try
        {
            Clock.ResetSynchronization();

            _ = Assert.Throws<ArgumentOutOfRangeException>(() => Clock.ApplyOffset(TimeSpan.MaxValue));
            _ = Assert.Throws<ArgumentOutOfRangeException>(() => Clock.NudgeOffset(TimeSpan.MaxValue));

            DateTime now = Clock.NowUtc();
            Assert.True(now > DateTime.UnixEpoch);
        }
        finally
        {
            Clock.ResetSynchronization();
        }
    }
}
