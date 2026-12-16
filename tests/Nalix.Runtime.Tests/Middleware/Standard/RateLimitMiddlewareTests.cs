// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.ProtocolFrames;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Options;
using Nalix.Runtime.Tests.TestSupport;
using Nalix.Runtime.Throttling;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Middleware.Standard;

// PolicyRateLimiter creates the process-wide TokenBucketLimiter (and its cleanup job) in InstanceManager.
[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class RateLimitMiddlewareTests
{
    /// <summary>
    /// A handler without <see cref="PacketRateLimitAttribute"/> falls back to the global per-endpoint limiter.
    /// A connection that has no endpoint cannot be keyed there: it must be denied (fail-closed, as the
    /// attribute path already does) instead of throwing out of the middleware.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenGlobalPathConnectionHasNoEndpoint_DeniesWithoutThrowing()
    {
        using TokenBucketLimiter global = new(new TokenBucketOptions());
        using PolicyRateLimiter policy = new();
        RateLimitMiddleware middleware = new(policy, global);

        IConnection connection = Substitute.For<IConnection>();
        _ = connection.NetworkEndpoint.Returns((INetworkEndpoint)null!);
        _ = connection.Attributes.Returns(ObjectMap<AttributeKey, object>.Rent());

        IPacketSender sender = Substitute.For<IPacketSender>();
        IPacketContext<IPacket> context = CreateContext(connection, sender);

        bool nextCalled = false;
        await middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.CompletedTask;
        });

        nextCalled.Should().BeFalse("a request whose endpoint cannot be rate limited must not reach the handler");
        _ = sender.Received(1).SendAsync(
            Arg.Is<IPacket>(p => p is Directive && ((Directive)p).Reason == ProtocolReason.RATE_LIMITED),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A connection with an endpoint keeps going through the global limiter and reaches the handler while allowed.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenGlobalPathConnectionHasEndpoint_CallsNext()
    {
        using TokenBucketLimiter global = new(new TokenBucketOptions());
        using PolicyRateLimiter policy = new();
        RateLimitMiddleware middleware = new(policy, global);

        using FakeConnection connection = new();
        IPacketSender sender = Substitute.For<IPacketSender>();
        IPacketContext<IPacket> context = CreateContext(connection, sender);

        bool nextCalled = false;
        await middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.CompletedTask;
        });

        nextCalled.Should().BeTrue();
    }

    private static IPacketContext<IPacket> CreateContext(IConnection connection, IPacketSender sender)
    {
        IPacketContext<IPacket> context = Substitute.For<IPacketContext<IPacket>>();
        _ = context.Connection.Returns(connection);
        _ = context.Packet.Returns(new TestPacket());
        _ = context.Sender.Returns(sender);
        _ = context.Attributes.Returns(new PacketMetadata(
            new PacketOpcodeAttribute(1), timeout: null, permission: null, encryption: null, rateLimit: null));
        _ = context.CancellationToken.Returns(CancellationToken.None);
        return context;
    }
}
