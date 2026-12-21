// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nalix.Abstractions.Networking;
using Nalix.Runtime.Options;
using Nalix.Runtime.Throttling;

namespace Nalix.Runtime.Internal.RateLimiting;

/// <summary>
/// Implements <see cref="RateLimitPartition.Connection"/>: every connection owns its buckets (and lockout), while an
/// optional soft-only per-endpoint aggregate bucket bounds what one address can send across all of its connections.
/// </summary>
/// <remarks>
/// Per-connection and aggregate states live in the same <see cref="TokenBucketLimiter"/> shard maps as the endpoint
/// partition does, so the stale-entry sweep and <c>MaxTrackedEndpoints</c> cover them. Per-connection states are also
/// released as soon as the connection closes.
/// </remarks>
internal static class PartitionedRateLimit
{
    /// <summary>The per-connection (and aggregate) subjects of one opcode, cached in <see cref="IConnection.RateLimitCache"/>.</summary>
    internal sealed class Subjects
    {
        private readonly TokenBucketLimiter _limiter;

        public Subjects(
            TokenBucketLimiter limiter,
            PolicyRateLimiter.ScopedEndpoint connectionKey,
            PolicyRateLimiter.ScopedEndpoint? aggregateKey,
            in TokenBucketLimiter.RateLimitPolicy aggregatePolicy)
        {
            _limiter = limiter;
            this.ConnectionKey = connectionKey;
            this.AggregateKey = aggregateKey;
            this.AggregatePolicy = aggregatePolicy;
        }

        public PolicyRateLimiter.ScopedEndpoint ConnectionKey { get; }

        public PolicyRateLimiter.ScopedEndpoint? AggregateKey { get; }

        public TokenBucketLimiter.RateLimitPolicy AggregatePolicy { get; }

        /// <summary>Releases this connection's bucket. The shared aggregate bucket is left to the stale sweep.</summary>
        /// <param name="sender">Unused.</param>
        /// <param name="args">Unused.</param>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "EventHandler signature.")]
        public void OnConnectionClosed(object? sender, IConnectionEventArgs args) => _ = _limiter.Remove(this.ConnectionKey);
    }

    /// <summary>Evaluates an attribute-driven policy for the connection.</summary>
    public static TokenBucketLimiter.RateLimitDecision Evaluate(
        TokenBucketLimiter limiter, IConnection connection, ushort opCode, string? policyId,
        in TokenBucketLimiter.RateLimitPolicy policy)
    {
        Subjects subjects = GET_SUBJECTS(limiter, connection, opCode, policyId, isGlobal: false, in policy);

        TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(subjects.ConnectionKey, in policy);
        if (!decision.Allowed || subjects.AggregateKey is null)
        {
            return decision;
        }

        TokenBucketLimiter.RateLimitPolicy aggregate = subjects.AggregatePolicy;
        TokenBucketLimiter.RateLimitDecision aggregateDecision = limiter.Evaluate(subjects.AggregateKey, in aggregate);
        if (aggregateDecision.Allowed)
        {
            return decision;
        }

        // The packet is not delivered, so it must not use up the connection's own budget either. Otherwise a
        // connection that stays within its limit while others on the same address spend the aggregate runs dry and
        // is hard-locked out, which the soft-only aggregate is meant to prevent.
        limiter.Refund(subjects.ConnectionKey, in policy);
        return aggregateDecision;
    }

    /// <summary>Evaluates the global fallback bucket (options-driven) for the connection.</summary>
    public static TokenBucketLimiter.RateLimitDecision EvaluateGlobal(TokenBucketLimiter limiter, IConnection connection, ushort opCode)
    {
        Subjects subjects = GET_SUBJECTS(limiter, connection, opCode, policyId: null, isGlobal: true, default);

        TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(subjects.ConnectionKey);
        if (!decision.Allowed || subjects.AggregateKey is null)
        {
            return decision;
        }

        TokenBucketLimiter.RateLimitPolicy aggregate = subjects.AggregatePolicy;
        TokenBucketLimiter.RateLimitDecision aggregateDecision = limiter.Evaluate(subjects.AggregateKey, in aggregate);
        if (aggregateDecision.Allowed)
        {
            return decision;
        }

        // Not delivered: give the connection's token back (see Evaluate).
        limiter.Refund(subjects.ConnectionKey);
        return aggregateDecision;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Subjects GET_SUBJECTS(
        TokenBucketLimiter limiter, IConnection connection, ushort opCode, string? policyId, bool isGlobal,
        in TokenBucketLimiter.RateLimitPolicy policy)
    {
        ConcurrentDictionary<ushort, object> cache = connection.RateLimitCache;
        if (cache.TryGetValue(opCode, out object? existing) && existing is Subjects found)
        {
            return found;
        }

        return CREATE_SUBJECTS_SLOW(limiter, connection, cache, opCode, policyId, isGlobal, in policy);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Subjects CREATE_SUBJECTS_SLOW(
        TokenBucketLimiter limiter, IConnection connection, ConcurrentDictionary<ushort, object> cache,
        ushort opCode, string? policyId, bool isGlobal, in TokenBucketLimiter.RateLimitPolicy policy)
    {
        TokenBucketOptions options = limiter.Options;
        INetworkEndpoint endpoint = connection.NetworkEndpoint;

        // The global fallback bucket is one per address in the Endpoint partition, shared by every opcode that has no
        // [PacketRateLimit]. Key it without the opcode here too, so a connection gets one global bucket, not one per opcode.
        ushort keyOp = isGlobal ? (ushort)0 : opCode;

        PolicyRateLimiter.ScopedEndpoint connectionKey = new(keyOp, policyId, endpoint, perConnection: true, connection.ConnectionId, isGlobal);
        PolicyRateLimiter.ScopedEndpoint? aggregateKey = null;
        TokenBucketLimiter.RateLimitPolicy aggregatePolicy = default;

        int multiplier = options.EndpointAggregateMultiplier;
        if (multiplier > 0)
        {
            aggregateKey = new PolicyRateLimiter.ScopedEndpoint(keyOp, policyId, endpoint, perConnection: false, 0UL, isGlobal);
            aggregatePolicy = isGlobal
                ? BUILD_AGGREGATE(options.RefillTokensPerSecond, options.CapacityTokens, options.TokenScale, options.MaxSoftViolations, multiplier)
                : BUILD_AGGREGATE(policy.Rps, policy.CapacityMicro / (double)policy.TokenScale, policy.TokenScale, policy.MaxSoftViolations, multiplier);
        }

        Subjects created = new(limiter, connectionKey, aggregateKey, in aggregatePolicy);
        if (!cache.TryAdd(opCode, created))
        {
            if (cache.TryGetValue(opCode, out object? winner) && winner is Subjects won)
            {
                return won;
            }

            cache[opCode] = created;
        }

        // Release this connection's bucket as soon as it closes (also covers the stale sweep for abrupt resets).
        connection.ConnectionClosed += created.OnConnectionClosed;
        return created;
    }

    private static TokenBucketLimiter.RateLimitPolicy BUILD_AGGREGATE(
        double refillPerSecond, double burst, int tokenScale, int maxSoftViolations, int multiplier)
    {
        // Rounded to whole tokens/second (RateLimitPolicy takes an int rate) and clamped so scaling can never overflow.
        int rps = (int)Math.Clamp(Math.Round(refillPerSecond * multiplier), 1.0, int.MaxValue);
        double cap = Math.Clamp(burst * multiplier, 1.0, 1_000_000_000.0);

        // hardLockoutSec = 0: the aggregate only ever soft-throttles, so one abuser cannot lock out a shared address.
        return new TokenBucketLimiter.RateLimitPolicy(rps, cap, tokenScale, Stopwatch.Frequency, hardLockoutSec: 0, maxSoftViolations);
    }
}
