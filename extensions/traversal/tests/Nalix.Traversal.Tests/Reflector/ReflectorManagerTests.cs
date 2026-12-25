// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Traversal.Reflector;
using NSubstitute;

namespace Nalix.Traversal.Tests.Reflector;

/// <summary>
/// Verifies reflector session allocation and lookup in <see cref="ReflectorManager"/>.
/// </summary>
public sealed class ReflectorManagerTests
{
    [Fact]
    public void CreateSession_WhenCalled_ReturnsNonZeroTokenThatResolvesToSession()
    {
        ReflectorManager manager = new();
        IConnection requester = Substitute.For<IConnection>();

        ulong token = manager.CreateSession(peerA: 1UL, peerB: 2UL, requester);

        Assert.NotEqual(0UL, token);
        Assert.True(manager.TryGetSession(token, out ReflectorSession? session));
        Assert.Equal(token, session.Token);
        Assert.Equal(1UL, session.PeerAId);
        Assert.Equal(2UL, session.PeerBId);
    }

    [Fact]
    public void CreateSession_WhenRequesterAlreadyClosed_DoesNotKeepSession()
    {
        ReflectorManager manager = new();
        IConnection requester = Substitute.For<IConnection>();
        _ = requester.IsDisposed.Returns(true);
        _ = requester.IsClosing.Returns(true);

        ulong token = manager.CreateSession(1UL, 2UL, requester);

        Assert.False(manager.TryGetSession(token, out _));
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public void CreateSession_WhenTargetAlreadyClosed_DoesNotKeepSession()
    {
        ReflectorManager manager = new();
        IConnection target = Substitute.For<IConnection>();
        _ = target.IsDisposed.Returns(true);
        _ = target.IsClosing.Returns(true);

        ulong token = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>(), target);

        Assert.False(manager.TryGetSession(token, out _));
        Assert.Equal(0, manager.Count);
    }

    [Fact]
    public void RemoveSession_WhenBoundToTarget_UnsubscribesFromTarget()
    {
        ReflectorManager manager = new();
        IConnection target = Substitute.For<IConnection>();
        ulong token = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>(), target);

        manager.RemoveSession(token);

        target.Received(1).ConnectionClosed += Arg.Any<System.EventHandler<IConnectionEventArgs>>();
        target.Received(1).ConnectionClosed -= Arg.Any<System.EventHandler<IConnectionEventArgs>>();
    }

    [Fact]
    public void CreateSession_WhenCalledTwice_IssuesDistinctTokens()
    {
        ReflectorManager manager = new();

        ulong first = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>());
        ulong second = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>());

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void TryGetSession_WhenTokenIsUnknown_ReturnsFalse()
    {
        ReflectorManager manager = new();

        bool found = manager.TryGetSession(0xDEADUL, out ReflectorSession? session);

        Assert.False(found);
        Assert.Null(session);
    }

    [Fact]
    public void RemoveSession_WhenSessionExists_MakesTokenUnresolvable()
    {
        ReflectorManager manager = new();
        ulong token = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>());

        manager.RemoveSession(token);

        Assert.False(manager.TryGetSession(token, out _));
    }

    [Fact]
    public void RemoveSession_WhenTokenIsUnknown_DoesNotThrow()
    {
        ReflectorManager manager = new();

        manager.RemoveSession(123UL);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateSession_WhileAPeerCloses_DoesNotKeepSession(bool requesterCloses)
    {
        ReflectorManager manager = new();
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Connection closing = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        IConnection other = Substitute.For<IConnection>();
        ulong token = 0;
        closing.ConnectionClosed += (_, _) => token = requesterCloses
            ? manager.CreateSession(1UL, 2UL, closing, other)
            : manager.CreateSession(1UL, 2UL, other, closing);

        closing.Dispose();

        Assert.NotEqual(0UL, token);
        Assert.False(manager.TryGetSession(token, out _));
        Assert.Equal(0, manager.Count);
    }
}
