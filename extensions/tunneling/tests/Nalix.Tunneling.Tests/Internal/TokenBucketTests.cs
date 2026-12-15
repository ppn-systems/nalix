// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Nalix.Environment.Time;
using Nalix.Tunneling.Internal;

namespace Nalix.Tunneling.Tests.Internal;

/// <summary>
/// Verifies the byte-rate limiter that caps a tunnel's throughput.
/// </summary>
public sealed class TokenBucketTests
{
    [Fact]
    public void TryConsume_WhenAmountExceedsCapacity_ReturnsFalse()
    {
        TokenBucket bucket = new(capacity: 100, fillRate: 0);

        Assert.False(bucket.TryConsume(101));
    }

    [Fact]
    public void TryConsume_WhenBucketStartsFull_AllowsCapacityThenRejectsWithoutRefill()
    {
        TokenBucket bucket = new(capacity: 100, fillRate: 0);

        Assert.True(bucket.TryConsume(60));
        Assert.True(bucket.TryConsume(40));
        Assert.False(bucket.TryConsume(1));
    }

    [Fact]
    public async Task ConsumeOrWaitAsync_WhenAmountExceedsCapacity_ClampsToCapacityAndCompletes()
    {
        TokenBucket bucket = new(capacity: 50, fillRate: 1_000_000);

        await bucket.ConsumeOrWaitAsync(500).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConsumeOrWaitAsync_WhenBucketIsEmpty_WaitsForRefillBeforeCompleting()
    {
        // 1000 bytes/s: draining the bucket and asking for 50 more bytes must take roughly 50 ms.
        TokenBucket bucket = new(capacity: 100, fillRate: 1000);
        Assert.True(bucket.TryConsume(100));

        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        await bucket.ConsumeOrWaitAsync(50).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        watch.Stop();

        Assert.True(watch.ElapsedMilliseconds >= 30, $"Expected a refill wait, took {watch.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void TryConsume_AfterIdleLongEnoughToOverflowRefillMath_RefillsToCapacity()
    {
        const long fillRate = 10 * 1024 * 1024;
        TokenBucket bucket = new(capacity: 1000, fillRate: fillRate);
        Assert.True(bucket.TryConsume(1000));

        MoveLastRefillBack(bucket, OverflowingIdleTicks(fillRate));

        Assert.True(bucket.TryConsume(1000));
    }

    [Fact]
    public async Task ConsumeOrWaitAsync_AfterIdleLongEnoughToOverflowRefillMath_CompletesWithoutWaiting()
    {
        const long fillRate = 10 * 1024 * 1024;
        TokenBucket bucket = new(capacity: 1000, fillRate: fillRate);
        Assert.True(bucket.TryConsume(1000));

        MoveLastRefillBack(bucket, OverflowingIdleTicks(fillRate));

        await bucket.ConsumeOrWaitAsync(1000).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    // The smallest idle period, in monotonic clock ticks, for which idleTicks * fillRate no longer fits in a long.
    private static long OverflowingIdleTicks(long fillRate) => (long.MaxValue / fillRate) + 1;

    private static void MoveLastRefillBack(TokenBucket bucket, long ticks)
    {
        FieldInfo field = typeof(TokenBucket).GetField("_lastRefillTicks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        field.SetValue(bucket, Clock.MonoTicksNow() - ticks);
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

    private static void MoveLastRefillBack(TokenBucket bucket, TimeSpan elapsed)
    {
        FieldInfo field = typeof(TokenBucket).GetField("_lastRefillTicks", BindingFlags.Instance | BindingFlags.NonPublic)!;
        long ticks = (long)(elapsed.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        field.SetValue(bucket, (long)field.GetValue(bucket)! - ticks);
    }
}
