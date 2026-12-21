// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Nalix.Environment.Time;
using Nalix.Traversal.Internal;

namespace Nalix.Traversal.Tests.Internal;

/// <summary>
/// Verifies the byte-rate limiter that caps how much data a reflector session may relay.
/// </summary>
public sealed class TokenBucketTests
{
    [Fact]
    public void TryConsume_WhenAmountExceedsCapacity_ReturnsFalse()
    {
        TokenBucket bucket = new(capacity: 512, fillRate: 0);

        Assert.False(bucket.TryConsume(513));
    }

    [Fact]
    public void TryConsume_WhenBucketStartsFull_AllowsCapacityThenRejectsWithoutRefill()
    {
        TokenBucket bucket = new(capacity: 512, fillRate: 0);

        Assert.True(bucket.TryConsume(256));
        Assert.True(bucket.TryConsume(256));
        Assert.False(bucket.TryConsume(1));
    }

    [Fact]
    public void TryConsume_WhenRejected_DoesNotDrainTokens()
    {
        TokenBucket bucket = new(capacity: 100, fillRate: 0);
        Assert.True(bucket.TryConsume(90));

        Assert.False(bucket.TryConsume(20));
        Assert.True(bucket.TryConsume(10));
    }

    [Fact]
    public void TryConsume_AfterIdleLongEnoughToOverflowRefillMath_RefillsToCapacity()
    {
        const long fillRate = 10 * 1024 * 1024;
        TokenBucket bucket = new(capacity: 1000, fillRate: fillRate);
        Assert.True(bucket.TryConsume(1000));

        // The smallest idle period, in monotonic clock ticks, for which idleTicks * fillRate no longer fits in a long.
        long idleTicks = (long.MaxValue / fillRate) + 1;
        FieldInfo field = typeof(TokenBucket).GetField("_lastRefillTicks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(bucket, Clock.MonoTicksNow() - idleTicks);

        Assert.True(bucket.TryConsume(1000));
    }

    [Fact]
    public void TryConsume_BetweenRefills_PreservesFractionalTokens()
    {
        // One token per second. After 1.5 s and then another 0.6 s (2.1 s in all), two tokens have been earned.
        TokenBucket bucket = new(capacity: 10, fillRate: 1);
        Assert.True(bucket.TryConsume(10));

        MoveLastRefillBack(bucket, TimeSpan.FromSeconds(1.5));
        Assert.True(bucket.TryConsume(1));

        MoveLastRefillBack(bucket, TimeSpan.FromSeconds(0.6));
        Assert.True(bucket.TryConsume(1), "the half token left over from the first refill was discarded");
    }

    [Fact]
    public void TryConsume_WhenCapacityIsMaxValue_RefillsWithoutOverflowing()
    {
        // long.MaxValue is a legal capacity (a session limit set out of reach). A refill of a nearly full bucket
        // must top it up to the capacity instead of overflowing the balance into a negative number.
        TokenBucket bucket = new(capacity: long.MaxValue, fillRate: long.MaxValue);
        Assert.True(bucket.TryConsume(1000));

        MoveLastRefillBack(bucket, TimeSpan.FromSeconds(1));

        Assert.True(bucket.TryConsume(1000));
        Assert.True(bucket.TryConsume(1000));
    }

    private static void MoveLastRefillBack(TokenBucket bucket, TimeSpan elapsed)
    {
        FieldInfo field = typeof(TokenBucket).GetField("_lastRefillTicks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        long ticks = (long)(elapsed.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        field.SetValue(bucket, (long)field.GetValue(bucket)! - ticks);
    }
}
