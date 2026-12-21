// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions;
using Nalix.Runtime.Internal.RateLimiting;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Options;
using Nalix.Runtime.Tests.TestSupport;
using Nalix.Runtime.Throttling;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.RateLimiting;

// PolicyRateLimiter / RateLimitMiddleware resolve process-wide services (DirectiveGuard options, task manager).
[Collection(TestCollections.ProcessWideServices)]
public sealed class PartitionedRateLimitTests
{
    private const ushort OpCode = 0x7A01;

    private static TokenBucketOptions CreateOptions(RateLimitPartition partition, int multiplier, int capacity = 10)
        => new()
        {
            Partition = partition,
            EndpointAggregateMultiplier = multiplier,
            CapacityTokens = capacity,
            InitialTokens = -1,
            RefillTokensPerSecond = 0.001,
            MaxSoftViolations = 2,
            HardLockoutSeconds = 30,
            ShardCount = 8,
            AdaptiveThrottlingEnabled = false
        };

    [Fact]
    public void Evaluate_WhenPartitionIsEndpoint_SharesOneBucketAcrossConnections()
    {
        using TokenBucketLimiter engine = new(CreateOptions(RateLimitPartition.Endpoint, multiplier: 50, capacity: 4));
        using PolicyRateLimiter limiter = new(engine);
        PacketRateLimitAttribute rl = new(requestsPerSecond: 1, burst: 4);

        SharedAddressEndpoint endpoint = new("10.0.0.1");
        using FakeConnection a = new(endpoint);
        using FakeConnection b = new(endpoint);

        for (int i = 0; i < 4; i++)
        {
            limiter.Evaluate(new TestContext(a, OpCode, rl)).Allowed.Should().BeTrue();
        }

        // Same address, different connection: the default partition keeps the single shared bucket (and ignores the multiplier).
        limiter.Evaluate(new TestContext(b, OpCode, rl)).Allowed.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_When500ConnectionsShareOneAddressWithinTheirLimit_AllAreAllowed()
    {
        using TokenBucketLimiter engine = new(CreateOptions(RateLimitPartition.Connection, multiplier: 50, capacity: 10));
        using PolicyRateLimiter limiter = new(engine);
        PacketRateLimitAttribute rl = new(requestsPerSecond: 1, burst: 10);

        SharedAddressEndpoint endpoint = new("10.0.0.2");
        FakeConnection[] connections = new FakeConnection[500];
        try
        {
            int denied = 0;
            for (int c = 0; c < connections.Length; c++)
            {
                connections[c] = new FakeConnection(endpoint);
                if (!limiter.Evaluate(new TestContext(connections[c], OpCode, rl)).Allowed)
                {
                    denied++;
                }
            }

            denied.Should().Be(0, "500 connections x 1 request fits the aggregate capacity of 10 x 50");
        }
        finally
        {
            foreach (FakeConnection? connection in connections)
            {
                connection?.Dispose();
            }
        }
    }

    [Fact]
    public void Evaluate_WhenOneConnectionAbuses_LocksOutOnlyThatConnection()
    {
        using TokenBucketLimiter engine = new(CreateOptions(RateLimitPartition.Connection, multiplier: 0, capacity: 10));
        using PolicyRateLimiter limiter = new(engine);
        PacketRateLimitAttribute rl = new(requestsPerSecond: 1, burst: 10) { MaxSoftViolations = 2, HardLockoutSeconds = 30 };

        SharedAddressEndpoint endpoint = new("10.0.0.3");
        using FakeConnection abuser = new(endpoint);
        using FakeConnection bystander = new(endpoint);

        for (int i = 0; i < 10; i++)
        {
            limiter.Evaluate(new TestContext(abuser, OpCode, rl)).Allowed.Should().BeTrue();
        }

        TokenBucketLimiter.RateLimitDecision soft = limiter.Evaluate(new TestContext(abuser, OpCode, rl));
        soft.Allowed.Should().BeFalse();
        soft.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.SoftThrottle);

        TokenBucketLimiter.RateLimitDecision locked = limiter.Evaluate(new TestContext(abuser, OpCode, rl));
        locked.Allowed.Should().BeFalse();
        locked.Reason.Should().Be(TokenBucketLimiter.RateLimitReason.HardLockout);

        limiter.Evaluate(new TestContext(bystander, OpCode, rl)).Allowed.Should().BeTrue("the lockout is per connection");
    }

    [Fact]
    public void Evaluate_WhenAggregateIsOnAndManyConnectionsAbuse_CapsAtAggregateCapacity()
    {
        using TokenBucketLimiter engine = new(CreateOptions(RateLimitPartition.Connection, multiplier: 50, capacity: 10));
        using PolicyRateLimiter limiter = new(engine);
        PacketRateLimitAttribute rl = new(requestsPerSecond: 1, burst: 10);

        SharedAddressEndpoint endpoint = new("10.0.0.4");
        FakeConnection[] connections = new FakeConnection[1000];
        long start = Stopwatch.GetTimestamp();
        int allowed = 0;
        bool anyHardLockout = false;
        try
        {
            for (int c = 0; c < connections.Length; c++)
            {
                connections[c] = new FakeConnection(endpoint);
                for (int i = 0; i < 10; i++)
                {
                    TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(new TestContext(connections[c], OpCode, rl));
                    if (decision.Allowed)
                    {
                        allowed++;
                    }
                    else if (decision.Reason == TokenBucketLimiter.RateLimitReason.HardLockout)
                    {
                        anyHardLockout = true;
                    }
                }
            }

            double elapsedSec = Stopwatch.GetElapsedTime(start).TotalSeconds;

            // Aggregate capacity = 10 x 50 = 500 tokens, refilling at 50/s: nothing beyond what the elapsed time refilled.
            allowed.Should().BeInRange(500, 500 + (int)Math.Ceiling(elapsedSec * 50) + 1);
            anyHardLockout.Should().BeFalse("the aggregate only soft-throttles");
        }
        finally
        {
            foreach (FakeConnection? connection in connections)
            {
                connection?.Dispose();
            }
        }
    }

    [Fact]
    public void Evaluate_WhenPartitionIsSwitchedBackToEndpoint_KeepsEvaluating()
    {
        TokenBucketOptions options = CreateOptions(RateLimitPartition.Connection, multiplier: 0, capacity: 4);
        using TokenBucketLimiter engine = new(options);
        using PolicyRateLimiter limiter = new(engine);
        PacketRateLimitAttribute rl = new(requestsPerSecond: 1, burst: 4);

        using FakeConnection connection = new(new SharedAddressEndpoint("10.0.0.10"));
        limiter.Evaluate(new TestContext(connection, OpCode, rl)).Allowed.Should().BeTrue();

        // A configuration reload updates the live options object; the connection's cached entry is from the other partition.
        options.Partition = RateLimitPartition.Endpoint;

        Func<TokenBucketLimiter.RateLimitDecision> next = () => limiter.Evaluate(new TestContext(connection, OpCode, rl));
        next.Should().NotThrow().Which.Allowed.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_WhenConnectionCloses_ReleasesItsEntryButKeepsTheAggregate()
    {
        using TokenBucketLimiter engine = new(CreateOptions(RateLimitPartition.Connection, multiplier: 5, capacity: 3));
        using PolicyRateLimiter limiter = new(engine);
        PacketRateLimitAttribute rl = new(requestsPerSecond: 1, burst: 3);

        SharedAddressEndpoint endpoint = new("10.0.0.5");
        using FakeConnection connection = new(endpoint);

        for (int i = 0; i < 3; i++)
        {
            limiter.Evaluate(new TestContext(connection, OpCode, rl)).Allowed.Should().BeTrue();
        }

        TrackedCount(engine).Should().Be(2, "one per-connection entry plus the shared aggregate entry");

        connection.RaiseConnectionClosed();

        TrackedCount(engine).Should().Be(1, "only the shared aggregate entry remains (bounded by the stale sweep)");
    }

    [Fact]
    public void Evaluate_WhenAggregateIsSpentByAnotherConnection_DoesNotLockOutTheBystander()
    {
        using TokenBucketLimiter engine = new(CreateOptions(RateLimitPartition.Connection, multiplier: 1, capacity: 2));
        using PolicyRateLimiter limiter = new(engine);
        PacketRateLimitAttribute rl = new(requestsPerSecond: 1, burst: 2) { MaxSoftViolations = 2, HardLockoutSeconds = 30 };

        SharedAddressEndpoint endpoint = new("10.0.0.8");
        using FakeConnection abuser = new(endpoint);
        using FakeConnection bystander = new(endpoint);

        for (int i = 0; i < 2; i++)
        {
            limiter.Evaluate(new TestContext(abuser, OpCode, rl)).Allowed.Should().BeTrue();
        }

        // The abuser spent the aggregate (capacity 2 x 1). The bystander never gets a packet through, so it has not
        // used its own budget and must only ever see the aggregate's soft throttle, never its own hard lockout.
        for (int i = 0; i < 4; i++)
        {
            TokenBucketLimiter.RateLimitDecision decision = limiter.Evaluate(new TestContext(bystander, OpCode, rl));
            decision.Reason.Should().NotBe(TokenBucketLimiter.RateLimitReason.HardLockout, "attempt {0}", i + 1);
        }
    }

    [Fact]
    public void EvaluateGlobal_WhenAggregateIsSpentByAnotherConnection_DoesNotLockOutTheBystander()
    {
        using TokenBucketLimiter global = new(CreateOptions(RateLimitPartition.Connection, multiplier: 1, capacity: 2));

        SharedAddressEndpoint endpoint = new("10.0.0.9");
        using FakeConnection abuser = new(endpoint);
        using FakeConnection bystander = new(endpoint);

        for (int i = 0; i < 2; i++)
        {
            PartitionedRateLimit.EvaluateGlobal(global, abuser, OpCode).Allowed.Should().BeTrue();
        }

        for (int i = 0; i < 4; i++)
        {
            TokenBucketLimiter.RateLimitDecision decision = PartitionedRateLimit.EvaluateGlobal(global, bystander, OpCode);
            decision.Reason.Should().NotBe(TokenBucketLimiter.RateLimitReason.HardLockout, "attempt {0}", i + 1);
        }
    }

    [Fact]
    public async Task InvokeAsync_WhenGlobalPathUsesConnectionPartition_IsolatesConnectionsOnOneAddress()
    {
        using TokenBucketLimiter global = new(CreateOptions(RateLimitPartition.Connection, multiplier: 0, capacity: 2));
        using PolicyRateLimiter policy = new(global);
        RateLimitMiddleware middleware = new(policy, global);

        SharedAddressEndpoint endpoint = new("10.0.0.6");
        using FakeConnection noisy = new(endpoint);
        using FakeConnection quiet = new(endpoint);
        IPacketSender sender = Substitute.For<IPacketSender>();

        int reached = 0;
        for (int i = 0; i < 6; i++)
        {
            await middleware.InvokeAsync(CreateContext(noisy, sender), _ =>
            {
                reached++;
                return ValueTask.CompletedTask;
            });
        }

        reached.Should().Be(2, "the noisy connection only gets its own capacity");

        bool quietReached = false;
        await middleware.InvokeAsync(CreateContext(quiet, sender), _ =>
        {
            quietReached = true;
            return ValueTask.CompletedTask;
        });

        quietReached.Should().BeTrue();
    }

    [Theory]
    [InlineData(RateLimitPartition.Endpoint)]
    [InlineData(RateLimitPartition.Connection)]
    public async Task InvokeAsync_WhenOneConnectionCyclesUnattributedOpcodes_SharesOneGlobalBucket(RateLimitPartition partition)
    {
        using TokenBucketLimiter global = new(CreateOptions(partition, multiplier: 0, capacity: 2));
        using PolicyRateLimiter policy = new(global);
        RateLimitMiddleware middleware = new(policy, global);

        using FakeConnection connection = new(new SharedAddressEndpoint("10.0.0.7"));
        IPacketSender sender = Substitute.For<IPacketSender>();
        ushort[] opCodes = [0x0100, 0x0101, 0x0102];

        int reached = 0;
        for (int i = 0; i < 6; i++)
        {
            await middleware.InvokeAsync(CreateContext(connection, sender, opCodes[i % opCodes.Length]), _ =>
            {
                reached++;
                return ValueTask.CompletedTask;
            });
        }

        // docs/throttling.md: in the Connection partition the global bucket is keyed per connection with the same
        // capacity, so switching opcodes must not hand out a fresh bucket each time.
        reached.Should().Be(2);
    }

    private static int TrackedCount(TokenBucketLimiter engine)
    {
        System.Reflection.FieldInfo field = typeof(TokenBucketLimiter).GetField("_totalEndpointCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (int)field.GetValue(engine)!;
    }

    private static IPacketContext<IPacket> CreateContext(IConnection connection, IPacketSender sender, ushort? opCode = null)
    {
        IPacketContext<IPacket> context = Substitute.For<IPacketContext<IPacket>>();
        _ = context.Connection.Returns(connection);
        _ = context.Packet.Returns(opCode is ushort op ? new RawPacket(op) : new TestPacket());
        _ = context.Sender.Returns(sender);
        _ = context.Attributes.Returns(new PacketMetadata(
            new PacketOpcodeAttribute(1), timeout: null, permission: null, encryption: null, rateLimit: null));
        _ = context.CancellationToken.Returns(CancellationToken.None);
        return context;
    }

    private sealed class TestContext(IConnection connection, ushort opCode, PacketRateLimitAttribute? rateLimit) : IPacketContext<IPacket>
    {
        public bool EncryptedOnWire => false;

        public bool SkipOutbound => false;

        public IPacket Packet { get; } = new RawPacket(opCode);

        public IConnection Connection { get; } = connection;

        public PacketMetadata Attributes { get; } = new PacketMetadata(
            new PacketOpcodeAttribute(opCode), timeout: null, permission: null, encryption: null, rateLimit: rateLimit);

        public IPacketSender Sender => null!;

        public Nalix.Abstractions.Injection.IPacketScope Scope => null!;

        public CancellationToken CancellationToken => CancellationToken.None;

        public void ResetForPool()
        {
        }
    }

    private sealed class RawPacket(ushort opCode) : IPacket
    {
        public int Length => 0;

        public PacketHeader Header { get; set; } = new PacketHeader { OpCode = opCode };

        public byte[] Serialize() => [];

        public int Serialize(Span<byte> buffer) => 0;
    }
}
