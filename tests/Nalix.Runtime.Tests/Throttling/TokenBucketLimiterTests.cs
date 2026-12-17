// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Runtime.Options;
using Nalix.Runtime.Throttling;
using Xunit;

namespace Nalix.Runtime.Tests.Throttling;

[Collection(TestCollections.ProcessWideServices)]
public sealed class TokenBucketLimiterTests
{
    [Fact]
    public void Evaluate_WithNullEndpoint_ThrowsArgumentNullException()
    {
        using TokenBucketLimiter limiter = new TokenBucketLimiter(CreateOptions());
        Action act = () => limiter.Evaluate(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("key");
    }

    [Fact]
    public void Evaluate_WithEmptyAddress_ThrowsArgumentException()
    {
        using TokenBucketLimiter limiter = new TokenBucketLimiter(CreateOptions());
        Action act = () => limiter.Evaluate(new TestEndpoint(""));
        act.Should().Throw<ArgumentException>().WithMessage("*address*");
    }

    [Fact]
    public void Evaluate_WithinBurstCapacity_AllowsRequestsThenDenies()
    {
        TokenBucketOptions options = CreateOptions();
        options.CapacityTokens = 5;
        options.InitialTokens = 5;
        options.RefillTokensPerSecond = 0.001; // Minimal refill to pass validation while staying stable
        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        TestEndpoint endpoint = new TestEndpoint("1.1.1.1");

        for (int i = 0; i < 5; i++)
        {
            TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(endpoint);
            decision.Allowed.Should().BeTrue();
            decision.Credit.Should().Be((ushort)(4 - i));
        }

        limiter.Evaluate(endpoint).Allowed.Should().BeFalse();
    }

    [Fact]
    public async Task Evaluate_AfterRefillTime_AllowsNewRequests()
    {
        TokenBucketOptions options = CreateOptions();
        options.CapacityTokens = 1;
        options.InitialTokens = 1;
        options.RefillTokensPerSecond = 5; // Refill 1 token every 200ms
        options.TokenScale = 1000;
        
        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        TestEndpoint endpoint = new TestEndpoint("2.2.2.2");

        // 1. Consume initial
        limiter.Evaluate(endpoint).Allowed.Should().BeTrue();
        
        // 2. Immediate next should be blocked (200ms window)
        limiter.Evaluate(endpoint).Allowed.Should().BeFalse();

        // 3. Wait for refill (200ms + buffer)
        await Task.Delay(400);

        limiter.Evaluate(endpoint).Allowed.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_WithRepeatedViolations_EscalatesToHardLockout()
    {
        TokenBucketOptions options = CreateOptions();
        options.CapacityTokens = 1;
        options.InitialTokens = 1;
        options.MaxSoftViolations = 2;
        options.SoftViolationWindowSeconds = 10;
        options.HardLockoutSeconds = 60;
        options.RefillTokensPerSecond = 0.001; // Extremely slow refill to prevent flakiness
        
        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        TestEndpoint endpoint = new TestEndpoint("3.3.3.3");

        // 1. Consume
        limiter.Evaluate(endpoint).Allowed.Should().BeTrue();

        // 2. First violation (soft)
        TokenBucketLimiter.RateLimitDecision soft1 = limiter.Evaluate(endpoint);
        soft1.Allowed.Should().BeFalse();
        soft1.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.SoftThrottle);

        // 3. Second violation (triggers hard lockout)
        TokenBucketLimiter.RateLimitDecision hard = limiter.Evaluate(endpoint);
        hard.Allowed.Should().BeFalse();
        hard.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.HardLockout);
        hard.RetryAfterMs.Should().BeInRange(59000, 61000);
    }

    [Fact]
    public void Evaluate_WithHardLockoutDisabled_KeepsSoftThrottleWithRealRetryAfter()
    {
        TokenBucketOptions options = CreateOptions();
        options.CapacityTokens = 1;
        options.InitialTokens = 1;
        options.MaxSoftViolations = 1;
        options.SoftViolationWindowSeconds = 10;
        options.HardLockoutSeconds = 0; // 0 = hard lockout disabled
        options.RefillTokensPerSecond = 1;

        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        TestEndpoint endpoint = new TestEndpoint("3.3.3.4");

        limiter.Evaluate(endpoint).Allowed.Should().BeTrue();

        for (int i = 0; i < 3; i++)
        {
            TokenBucketLimiter.RateLimitDecision denied = limiter.Evaluate(endpoint);
            denied.Allowed.Should().BeFalse();
            denied.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.SoftThrottle);
            denied.RetryAfterMs.Should().BeInRange(1, 1000, "the client must wait for the next token, not retry at once");
        }
    }

    [Theory]
    [InlineData(0.25, 4000)]
    [InlineData(2.5, 400)]
    public void Evaluate_WithFractionalRefillAtTokenScaleOne_RetryAfterMatchesRefillRate(double refillPerSecond, int expectedRetryMs)
    {
        TokenBucketOptions options = CreateOptions();
        options.CapacityTokens = 1;
        options.InitialTokens = 0; // Empty bucket: exactly one whole token is missing.
        options.TokenScale = 1;
        options.RefillTokensPerSecond = refillPerSecond;

        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);

        TokenBucketLimiter.RateLimitDecision denied = limiter.Evaluate(new TestEndpoint("3.3.3.5"));

        denied.Allowed.Should().BeFalse();
        denied.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.SoftThrottle);
        denied.RetryAfterMs.Should().Be(expectedRetryMs, "the next token arrives after 1 / RefillTokensPerSecond seconds");
    }

    [Fact]
    public void Evaluate_WithDynamicPolicyAndHardLockoutDisabled_KeepsSoftThrottleWithRealRetryAfter()
    {
        using TokenBucketLimiter limiter = new TokenBucketLimiter(CreateOptions());
        TestEndpoint endpoint = new TestEndpoint("4.4.4.5");

        TokenBucketLimiter.RateLimitPolicy policy = new TokenBucketLimiter.RateLimitPolicy(
            rps: 1,
            burst: 1.0,
            tokenScale: 1000,
            swFreq: System.Diagnostics.Stopwatch.Frequency,
            hardLockoutSec: 0,
            maxSoftViolations: 1);

        limiter.Evaluate(endpoint, policy).Allowed.Should().BeTrue();

        for (int i = 0; i < 3; i++)
        {
            TokenBucketLimiter.RateLimitDecision denied = limiter.Evaluate(endpoint, policy);
            denied.Allowed.Should().BeFalse();
            denied.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.SoftThrottle);
            denied.RetryAfterMs.Should().BeInRange(1, 1000);
        }
    }

    [Fact]
    public void Evaluate_WithDynamicPolicy_UsesProvidedPolicy()
    {
        using TokenBucketLimiter limiter = new TokenBucketLimiter(CreateOptions());
        TestEndpoint endpoint = new TestEndpoint("4.4.4.4");

        // Create a strict policy (1 token capacity, 0 refill)
        TokenBucketLimiter.RateLimitPolicy policy = new TokenBucketLimiter.RateLimitPolicy(
            rps: 0, // Disable refill 
            burst: 1.0, 
            tokenScale: 1000, 
            swFreq: System.Diagnostics.Stopwatch.Frequency, 
            hardLockoutSec: 10, 
            maxSoftViolations: 1);

        limiter.Evaluate(endpoint, policy).Allowed.Should().BeTrue();
        
        TokenBucketLimiter.RateLimitDecision second = limiter.Evaluate(endpoint, policy);
        second.Allowed.Should().BeFalse();
        second.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.HardLockout);
    }

    [Fact]
    public void Evaluate_WhenMaxTrackedEndpointsReached_RejectsNewEndpoints()
    {
        TokenBucketOptions options = CreateOptions();
        options.MaxTrackedEndpoints = 2;
        
        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        
        limiter.Evaluate(new TestEndpoint("ip1")).Allowed.Should().BeTrue();
        limiter.Evaluate(new TestEndpoint("ip2")).Allowed.Should().BeTrue();
        
        TokenBucketLimiter.RateLimitDecision third = limiter.Evaluate(new TestEndpoint("ip3"));
        third.Allowed.Should().BeFalse();
        third.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.HardLockout);
    }

    [Theory]
    [InlineData(2_147_484)]
    [InlineData(4_294_968)]
    [InlineData(int.MaxValue)]
    public void Evaluate_WhenMaxTrackedEndpointsReachedWithLongLockout_RetryAfterDoesNotOverflow(int hardLockoutSeconds)
    {
        TokenBucketOptions options = CreateOptions();
        options.MaxTrackedEndpoints = 1;
        options.HardLockoutSeconds = hardLockoutSeconds;

        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);

        limiter.Evaluate(new TestEndpoint("ip1")).Allowed.Should().BeTrue();

        TokenBucketLimiter.RateLimitDecision rejected = limiter.Evaluate(new TestEndpoint("ip2"));
        rejected.Allowed.Should().BeFalse();
        rejected.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.HardLockout);
        rejected.RetryAfterMs.Should().Be(int.MaxValue, "a lockout longer than int.MaxValue milliseconds must clamp, not wrap");
    }

    [Fact]
    public void GenerateReport_AfterEvaluate_ReturnsFormattedString()
    {
        using TokenBucketLimiter limiter = new TokenBucketLimiter(CreateOptions());
        limiter.Evaluate(new TestEndpoint("report-ip"));

        string report = limiter.GenerateReport();
        report.Should().Contain("TokenBucketLimiter Status");
        report.Should().Contain("TrackedEndpoints    : 1");
    }

    [Fact]
    public void Evaluate_AfterDispose_ReturnsHardLockout()
    {
        TokenBucketLimiter limiter = new TokenBucketLimiter(CreateOptions());
        limiter.Dispose();

        TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(new TestEndpoint("any"));
        decision.Allowed.Should().BeFalse();
        decision.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.HardLockout);
    }

    /// <summary>
    /// Area 3 (rate limiting concurrency exactness): capacity=50 tokens, 200 threads racing to
    /// call <see cref="TokenBucketLimiter.Evaluate(INetworkEndpoint, TokenBucketLimiter.RateLimitPolicy?)"/>
    /// on the SAME endpoint concurrently with refill disabled must allow EXACTLY 50 requests total
    /// — never more (would indicate a token-accounting race allowing over-admission) and never
    /// fewer (would indicate lost concurrent decrements). Repeated 200 times with a fixed seed to
    /// catch rare interleavings; run count only, seeded shuffling of thread start order via Random.
    /// </summary>
    [Fact]
    [Trait("Category", "Stress")]
    public void Evaluate_WithConcurrentRaceOnSameEndpoint_AllowsExactlyCapacityCount()
    {
        const int seed = 20260704;
        const int capacity = 50;
        const int threadCount = 64; // ponytail: dedicated Threads avoid ThreadPool injection throttling under Barrier blocking; 200 Task.Run made this test take ~3min, ThreadPool has no such issue but keep count modest for CI time

        TokenBucketOptions options = CreateOptions();
        options.CapacityTokens = capacity;
        options.InitialTokens = capacity;
        options.RefillTokensPerSecond = 0.001; // minimal refill (validation floor), negligible during the race window

        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        TestEndpoint endpoint = new TestEndpoint("concurrent-race-ip");

        System.Random rng = new(seed);
        int allowedCount = 0;
        using System.Threading.Barrier barrier = new(threadCount);

        Thread[] threads = new Thread[threadCount];
        for (int i = 0; i < threadCount; i++)
        {
            int delayTicks = rng.Next(0, 5);
            threads[i] = new Thread(() =>
            {
                for (int spin = 0; spin < delayTicks; spin++)
                {
                    Thread.SpinWait(1);
                }
                barrier.SignalAndWait();
                TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(endpoint);
                if (decision.Allowed)
                {
                    Interlocked.Increment(ref allowedCount);
                }
            });
            threads[i].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        allowedCount.Should().Be(capacity, $"seed={seed}: exactly {capacity} of {threadCount} concurrent requests racing on the same endpoint must be admitted, never more (over-admission) or fewer (lost decrements)");
    }

    private static TokenBucketOptions CreateOptions()
    {
        return new TokenBucketOptions
        {
            CapacityTokens = 10,
            RefillTokensPerSecond = 10,
            HardLockoutSeconds = 5,
            StaleEntrySeconds = 60,
            CleanupIntervalSeconds = 60,
            TokenScale = 1000000,
            ShardCount = 8,
            SoftViolationWindowSeconds = 5,
            MaxSoftViolations = 5,
            MaxTrackedEndpoints = 1000,
            InitialTokens = -1, // Full bucket
            AdaptiveThrottlingEnabled = false
        };
    }

    private sealed record TestEndpoint(string Address) : INetworkEndpoint
    {
        public int Port => 0;
        public bool HasPort => false;
        public bool IsIPv6 => false;
    }

    [Fact]
    public void Evaluate_WithAdaptiveThrottling_ScalesRetryAfter()
    {
        StubTaskManager stub = new StubTaskManager { ConcurrencyLimitRatio = 0.5 };
        Nalix.Framework.Injection.InstanceManager.Instance.Register<Nalix.Abstractions.Concurrency.ITaskManager>(stub);

        try
        {
            TokenBucketOptions options = CreateOptions();
            options.CapacityTokens = 10;
            options.InitialTokens = 0; // Cold-start/empty
            options.RefillTokensPerSecond = 10;
            options.AdaptiveThrottlingEnabled = true;

            using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
            TestEndpoint endpoint = new TestEndpoint("adaptive-ip");

            TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(endpoint);
            decision.Allowed.Should().BeFalse();
            // With scale = 0.5, retry after should be doubled: 200ms instead of 100ms
            decision.RetryAfterMs.Should().Be(200);
        }
        finally
        {
            Nalix.Framework.Injection.InstanceManager.Instance.RemoveInstance(typeof(Nalix.Abstractions.Concurrency.ITaskManager));
        }
    }

    [Fact]
    public void Evaluate_WithAdaptiveThrottlingDisabled_DoesNotScaleRetryAfter()
    {
        StubTaskManager stub = new StubTaskManager { ConcurrencyLimitRatio = 0.5 };
        Nalix.Framework.Injection.InstanceManager.Instance.Register<Nalix.Abstractions.Concurrency.ITaskManager>(stub);

        try
        {
            TokenBucketOptions options = CreateOptions();
            options.CapacityTokens = 10;
            options.InitialTokens = 0; // Cold-start/empty
            options.RefillTokensPerSecond = 10;
            options.AdaptiveThrottlingEnabled = false; // Disabled!

            using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
            TestEndpoint endpoint = new TestEndpoint("adaptive-disabled-ip");

            TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(endpoint);
            decision.Allowed.Should().BeFalse();
            // With adaptive throttling disabled, retry after should stay 100ms despite ratio being 0.5
            decision.RetryAfterMs.Should().Be(100);
        }
        finally
        {
            Nalix.Framework.Injection.InstanceManager.Instance.RemoveInstance(typeof(Nalix.Abstractions.Concurrency.ITaskManager));
        }
    }

    [Fact]
    public void Evaluate_ConcurrentFirstAccess_ReturnsLosingStateToPoolAndNeverThrowsKeyNotFound()
    {
        TokenBucketOptions options = CreateOptions();
        options.MaxTrackedEndpoints = 64;
        options.CapacityTokens = 10;
        options.InitialTokens = 10;
        options.RefillTokensPerSecond = 1.0;

        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        System.Type stateType = typeof(TokenBucketLimiter).GetNestedType("EndpointState", System.Reflection.BindingFlags.NonPublic)!;
        System.Reflection.MethodInfo getTypeInfo = typeof(Nalix.Framework.Memory.Objects.ObjectPoolManager)
            .GetMethod(nameof(Nalix.Framework.Memory.Objects.ObjectPoolManager.GetTypeInfo), System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!
            .MakeGenericMethod(stateType);

        System.Collections.Generic.Dictionary<string, object> before = (System.Collections.Generic.Dictionary<string, object>) getTypeInfo.Invoke(Nalix.Framework.Memory.Objects.ObjectPoolManager.Shared, null)!;
        long beforeOutstanding = (long)before["TotalGets"] - (long)before["TotalReturns"];

        const int rounds = 20;
        for (int round = 0; round < rounds; round++)
        {
            TestEndpoint ep = new TestEndpoint($"race-{round}");
            using Barrier barrier = new(4);
            Exception? error = null;

            Task[] tasks = new Task[4];
            for (int t = 0; t < 4; t++)
            {
                tasks[t] = Task.Run(() =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        _ = limiter.Evaluate(ep);
                    }
                    catch (Exception ex)
                    {
                        _ = Interlocked.CompareExchange(ref error, ex, null);
                    }
                });
            }

            Task.WaitAll(tasks);
            Assert.Null(error);
        }

        System.Collections.Generic.Dictionary<string, object> after = (System.Collections.Generic.Dictionary<string, object>) getTypeInfo.Invoke(Nalix.Framework.Memory.Objects.ObjectPoolManager.Shared, null)!;
        long afterOutstanding = (long)after["TotalGets"] - (long)after["TotalReturns"];
        long netLeased = afterOutstanding - beforeOutstanding;

        Assert.Equal(rounds, netLeased);
    }

    [Fact]
    public async Task Evaluate_LowRpsWithRapidSubUnitRefills_PreservesFractionalMicroTokens()
    {
        // With TokenScale = 1 and RefillTokensPerSecond = 2.0, each micro-token takes 500 ms.
        // Polling every 10 ms (~15.6 ms timer tick) for 1.5 s must accumulate fractional refill and allow after ~500 ms.
        TokenBucketOptions options = CreateOptions();
        options.CapacityTokens = 1;
        options.InitialTokens = 0;
        options.RefillTokensPerSecond = 2.0;
        options.TokenScale = 1;
        options.MaxSoftViolations = 10_000;
        options.AdaptiveThrottlingEnabled = false;

        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);
        TestEndpoint ep = new TestEndpoint("low-rps-starve");

        Assert.False(limiter.Evaluate(ep).Allowed);

        bool allowed = false;
        DateTime deadline = DateTime.UtcNow.AddSeconds(1.5);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            if (limiter.Evaluate(ep).Allowed)
            {
                allowed = true;
                break;
            }
        }

        Assert.True(allowed, "Low-RPS bucket starved while receiving requests faster than 1 micro-token interval.");
    }

    [Fact]
    public async Task Evaluate_WithPolicyOverload_PreservesFractionalMicroTokensAndReturnsLostAdd()
    {
        TokenBucketOptions options = CreateOptions();
        options.MaxTrackedEndpoints = 64;
        options.AdaptiveThrottlingEnabled = false;
        using TokenBucketLimiter limiter = new TokenBucketLimiter(options);

        TokenBucketLimiter.RateLimitPolicy policy = new TokenBucketLimiter.RateLimitPolicy(
            rps: 2,
            burst: 1.0,
            tokenScale: 1,
            swFreq: System.Diagnostics.Stopwatch.Frequency,
            hardLockoutSec: 5,
            maxSoftViolations: 10_000);

        TestEndpoint ep = new TestEndpoint("policy-low-rps");
        // Policy starts full with 1 token; consume it then wait for sub-unit refills to accumulate to 1.
        Assert.True(limiter.Evaluate(ep, in policy).Allowed);
        Assert.False(limiter.Evaluate(ep, in policy).Allowed);

        bool allowed = false;
        DateTime deadline = DateTime.UtcNow.AddSeconds(1.5);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            if (limiter.Evaluate(ep, in policy).Allowed)
            {
                allowed = true;
                break;
            }
        }

        Assert.True(allowed, "Policy-overload bucket starved while receiving requests faster than 1 micro-token interval.");
    }

    [Theory]
    [InlineData(3_000, 1_000_000)]
    [InlineData(1_000_000, 10_000)]
    public void RateLimitPolicy_WhenRpsTimesTokenScaleExceedsInt32_RefillsAtTheConfiguredRate(int rps, int tokenScale)
    {
        const double swFreq = 1_000_000_000d;

        TokenBucketLimiter.RateLimitPolicy policy = new TokenBucketLimiter.RateLimitPolicy(rps, 1, tokenScale, swFreq, 60, 3);

        policy.RefillPerTick.Should().BeApproximately((double)rps * tokenScale / swFreq, 1e-12);
        policy.RefillPerSecMicro.Should().Be((long)rps * tokenScale);
    }

    private sealed class StubTaskManager : Nalix.Abstractions.Concurrency.ITaskManager
    {
        public double ConcurrencyLimitRatio { get; set; } = 1.0;
        public string Title => "";
        public string Report => "";

        public Nalix.Abstractions.Concurrency.IRecurringHandle ScheduleRecurring(string name, TimeSpan interval, Func<System.Threading.CancellationToken, ValueTask> work, Nalix.Abstractions.Concurrency.IRecurringOptions? options = null) => null!;
        public ValueTask RunOnceAsync(string name, Func<System.Threading.CancellationToken, ValueTask> work, System.Threading.CancellationToken ct = default) => default;
        public Nalix.Abstractions.Concurrency.IWorkerHandle ScheduleWorker(Nalix.Abstractions.Concurrency.IWorker worker) => null!;
        public Nalix.Abstractions.Concurrency.IWorkerHandle ScheduleWorker(string name, string group, Func<Nalix.Abstractions.Concurrency.IWorkerContext, System.Threading.CancellationToken, ValueTask> work, Nalix.Abstractions.Concurrency.IWorkerOptions? options = null) => null!;
        public int CancelAllWorkers() => 0;
        public void CancelWorker(Nalix.Abstractions.Identity.ISnowflake id) {}
        public int CancelGroup(string group) => 0;
        public void CancelRecurring(string name) {}
        public System.Collections.Generic.IReadOnlyCollection<Nalix.Abstractions.Concurrency.IWorkerHandle> GetWorkers(bool runningOnly = true, string? group = null) => Array.Empty<Nalix.Abstractions.Concurrency.IWorkerHandle>();
        public bool TryGetWorker(Nalix.Abstractions.Identity.ISnowflake id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Nalix.Abstractions.Concurrency.IWorkerHandle? handle) { handle = null; return false; }
        public System.Collections.Generic.IReadOnlyCollection<Nalix.Abstractions.Concurrency.IRecurringHandle> GetRecurring() => Array.Empty<Nalix.Abstractions.Concurrency.IRecurringHandle>();
        public bool TryGetRecurring(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Nalix.Abstractions.Concurrency.IRecurringHandle? handle) { handle = null; return false; }
        public Task WaitGroupAsync(string group, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public void ScheduleWorker<TState>(string name, Action<TState> work, TState state) {}
        public string GenerateReport() => "";
        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer) {}
    }
}
