// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Traversal.Handlers;
using Nalix.Traversal.Packets;
using Nalix.Traversal.Reflector;
using Nalix.Traversal.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Traversal.Tests.Handlers;

/// <summary>
/// Verifies that <see cref="ReflectorInitHandler"/> binds each <see cref="ReflectorAllocated"/> to its request or pair.
/// </summary>
public sealed class ReflectorInitHandlerBindingTests
{
    private const ulong TargetPeerId = 2UL;
    private const ulong NonceFromClient = 0x5EEDUL;

    [Fact]
    public async Task HandleAsync_WhenRequested_ReplyEchoesNonceAndNamesTargetPeer()
    {
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        AttachHub(requester, CreateTarget());
        FakePacketSender sender = new();
        ReflectorInitHandler handler = new(new ReflectorManager());

        await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
            new ReflectorInit { TargetPeerId = TargetPeerId, RequestNonce = NonceFromClient },
            requester,
            sender));

        ReflectorAllocated reply = Assert.IsType<ReflectorAllocated>(Assert.Single(sender.Sent));
        Assert.True(reply.Success);
        Assert.Equal(TargetPeerId, reply.PeerId);
        Assert.Equal(NonceFromClient, reply.RequestNonce);
    }

    [Fact]
    public async Task HandleAsync_WhenTargetIsConnected_SendsNotificationToTarget()
    {
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        FakeConnection target = CreateTarget();
        AttachHub(requester, target);
        FakePacketSender sender = new();
        ReflectorInitHandler handler = new(new ReflectorManager());

        await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
            new ReflectorInit { TargetPeerId = TargetPeerId, RequestNonce = NonceFromClient },
            requester,
            sender));

        // The notification is encrypted on the wire, so its PeerId and RequestNonce are covered by the contract round-trip tests.
        Assert.Single(target.FakeTcp.SentMessages);
        Assert.Single(sender.Sent); // the requester still gets its own reply
    }

    [Fact]
    public async Task HandleAsync_WhenTargetDisconnectsLater_RemovesSession()
    {
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        FakeConnection target = CreateTarget();
        AttachHub(requester, target);
        ReflectorManager manager = new();
        ReflectorInitHandler handler = new(manager);

        await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
            new ReflectorInit { TargetPeerId = TargetPeerId, RequestNonce = NonceFromClient },
            requester,
            new FakePacketSender()));
        Assert.Equal(1, manager.Count);

        target.RaiseClosed();

        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public async Task HandleAsync_WhenTargetIsNotConnected_RepliesFailureAndAllocatesNoSession()
    {
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.GetConnection(TargetPeerId).Returns((IConnection?)null);
        requester.Attributes[ConnectionAttributes.OwnerHub] = hub;
        FakePacketSender sender = new();
        ReflectorManager manager = new();
        ReflectorInitHandler handler = new(manager);

        await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
            new ReflectorInit { TargetPeerId = TargetPeerId, RequestNonce = NonceFromClient },
            requester,
            sender));

        AssertFailureReply(sender);
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public async Task HandleAsync_WhenConnectionHasNoHub_RepliesFailureAndAllocatesNoSession()
    {
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        FakePacketSender sender = new();
        ReflectorManager manager = new();
        ReflectorInitHandler handler = new(manager);

        await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
            new ReflectorInit { TargetPeerId = TargetPeerId, RequestNonce = NonceFromClient },
            requester,
            sender));

        AssertFailureReply(sender);
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public async Task HandleAsync_WhenTargetIsTheRequester_RepliesFailureAndAllocatesNoSession()
    {
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.GetConnection(requester.ConnectionId).Returns(requester);
        requester.Attributes[ConnectionAttributes.OwnerHub] = hub;
        FakePacketSender sender = new();
        ReflectorManager manager = new();
        ReflectorInitHandler handler = new(manager);

        await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
            new ReflectorInit { TargetPeerId = requester.ConnectionId, RequestNonce = NonceFromClient },
            requester,
            sender));

        ReflectorAllocated reply = Assert.IsType<ReflectorAllocated>(Assert.Single(sender.Sent));
        Assert.False(reply.Success);
        Assert.Equal(0UL, reply.ReflectorToken);
        Assert.Equal(0, manager.Count);
        Assert.Empty(requester.FakeTcp.SentMessages);
    }

    [Fact]
    public async Task HandleAsync_WhenRequestedAgainForSameTarget_ReplacesEarlierSession()
    {
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        AttachHub(requester, CreateTarget());
        ReflectorManager manager = new();
        ReflectorInitHandler handler = new(manager);
        ulong[] tokens = new ulong[3];

        for (int i = 0; i < tokens.Length; i++)
        {
            FakePacketSender sender = new();
            await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
                new ReflectorInit { TargetPeerId = TargetPeerId, RequestNonce = NonceFromClient + (ulong)i },
                requester,
                sender));
            tokens[i] = Assert.IsType<ReflectorAllocated>(Assert.Single(sender.Sent)).ReflectorToken;
        }

        Assert.Equal(1, manager.Count);
        Assert.False(manager.TryGetSession(tokens[0], out _));
        Assert.False(manager.TryGetSession(tokens[1], out _));
        Assert.True(manager.TryGetSession(tokens[2], out _));
    }

    [Fact]
    public async Task HandleAsync_WhenRequestedForDifferentTargets_KeepsOneSessionPerTarget()
    {
        const ulong otherTargetId = 3UL;
        FakeConnection requester = new() { Level = PermissionLevel.USER };
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.GetConnection(TargetPeerId).Returns(CreateTarget());
        _ = hub.GetConnection(otherTargetId).Returns(CreateTarget());
        requester.Attributes[ConnectionAttributes.OwnerHub] = hub;
        ReflectorManager manager = new();
        ReflectorInitHandler handler = new(manager);

        foreach (ulong target in new[] { TargetPeerId, otherTargetId })
        {
            await handler.HandleAsync(new FakePacketContext<ReflectorInit>(
                new ReflectorInit { TargetPeerId = target, RequestNonce = NonceFromClient },
                requester,
                new FakePacketSender()));
        }

        Assert.Equal(2, manager.Count);
    }

    private static FakeConnection CreateTarget() => new("198.51.100.20")
    {
        Level = PermissionLevel.USER,
        Algorithm = CipherSuiteType.Chacha20Poly1305,
        Secret = new Bytes32(Enumerable.Repeat((byte)0x42, 32).ToArray()),
    };

    private static void AttachHub(FakeConnection requester, FakeConnection target)
    {
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.GetConnection(TargetPeerId).Returns(target);
        requester.Attributes[ConnectionAttributes.OwnerHub] = hub;
    }

    private static void AssertFailureReply(FakePacketSender sender)
    {
        ReflectorAllocated reply = Assert.IsType<ReflectorAllocated>(Assert.Single(sender.Sent));
        Assert.False(reply.Success);
        Assert.Equal(0UL, reply.ReflectorToken);
        Assert.Equal(TargetPeerId, reply.PeerId);
        Assert.Equal(NonceFromClient, reply.RequestNonce);
    }
}
