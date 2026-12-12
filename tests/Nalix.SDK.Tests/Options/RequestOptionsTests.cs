// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Threading.Tasks;
using Nalix.SDK.Options;
using Xunit;

namespace Nalix.SDK.Tests.Options;

public sealed class RequestOptionsTests
{
    [Fact]
    public void Validate_WhenTimeoutOrRetryNegative_ThrowsArgumentOutOfRangeException()
    {
        RequestOptions negativeTimeout = RequestOptions.Default.WithTimeout(-1);
        RequestOptions negativeRetry = RequestOptions.Default.WithRetry(-1);

        _ = Assert.Throws<ArgumentOutOfRangeException>(negativeTimeout.Validate);
        _ = Assert.Throws<ArgumentOutOfRangeException>(negativeRetry.Validate);
    }

    [Fact]
    public void With_WhenChained_ReturnsNewImmutableCopies()
    {
        RequestOptions original = RequestOptions.Default;
        RequestOptions changed = original.WithTimeout(1500).WithRetry(2).WithEncrypt();

        Assert.Equal(RequestOptions.DefaultTimeoutMs, original.TimeoutMs);
        Assert.Equal(0, original.RetryCount);
        Assert.Null(original.Encrypt);

        Assert.Equal(1500, changed.TimeoutMs);
        Assert.Equal(2, changed.RetryCount);
        Assert.True(changed.Encrypt);
    }

    [Fact]
    public async Task DelayBeforeRetryAsync_WhenDelayExceedsTimeoutButFitsDeadline_WaitsAndReturnsTrue()
    {
        RequestOptions options = RequestOptions.Default.WithTimeout(50).WithDeadline(10_000).WithRetryDelay(100);
        long start = Stopwatch.GetTimestamp();

        bool retry = await options.DelayBeforeRetryAsync(1, start, TestContext.Current.CancellationToken);

        Assert.True(retry);
        Assert.True(Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 70);
    }

    [Fact]
    public async Task DelayBeforeRetryAsync_WhenDelayExceedsDeadlineLeft_ReturnsFalseWithoutWaiting()
    {
        RequestOptions options = RequestOptions.Default.WithTimeout(50).WithDeadline(200).WithRetryDelay(5_000);
        long start = Stopwatch.GetTimestamp();

        bool retry = await options.DelayBeforeRetryAsync(1, start, TestContext.Current.CancellationToken);

        Assert.False(retry);
        Assert.True(Stopwatch.GetElapsedTime(start).TotalMilliseconds < 1_000);
    }
}
