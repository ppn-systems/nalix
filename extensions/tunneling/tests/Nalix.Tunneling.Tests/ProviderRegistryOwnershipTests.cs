// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Tunneling.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Tunneling.Tests;

public sealed class ProviderRegistryOwnershipTests
{
    [Fact]
    public void TryRegister_WhenChannelOwnedByAnotherConnection_ReturnsFalse()
    {
        ProviderRegistry registry = new();
        FakeConnection owner = new();
        FakeConnection squatter = new();

        Assert.True(registry.TryRegister(7, owner));

        bool registered = registry.TryRegister(7, squatter);

        Assert.False(registered);
    }

    [Fact]
    public void TryRegister_WhenChannelOwnedByAnotherConnection_KeepsOriginalOwner()
    {
        ProviderRegistry registry = new();
        FakeConnection owner = new();
        FakeConnection squatter = new();
        _ = registry.TryRegister(7, owner);

        _ = registry.TryRegister(7, squatter);

        Assert.True(registry.TryGetProvider(7, out IConnection? connection));
        Assert.Same(owner, connection);
    }

    [Fact]
    public void TryRegister_WhenOwnerDisconnects_ReleasesChannel()
    {
        ProviderRegistry registry = new();
        FakeConnection owner = new();
        _ = registry.TryRegister(7, owner);

        owner.RaiseClosed();

        Assert.False(registry.TryGetProvider(7, out _));
    }

    [Fact]
    public void TryRegister_WhenPreviousOwnerDisconnected_AllowsNewOwner()
    {
        ProviderRegistry registry = new();
        FakeConnection owner = new();
        FakeConnection replacement = new();
        _ = registry.TryRegister(7, owner);
        owner.RaiseClosed();

        bool registered = registry.TryRegister(7, replacement);

        Assert.True(registered);
        Assert.True(registry.TryGetProvider(7, out IConnection? connection));
        Assert.Same(replacement, connection);
    }

    [Fact]
    public void TryRegister_WhenConnectionAlreadyClosed_ReturnsFalse()
    {
        ProviderRegistry registry = new();
        FakeConnection closed = new();
        closed.Dispose();

        bool registered = registry.TryRegister(7, closed);

        Assert.False(registered);
    }

    [Fact]
    public void TryRegister_WhenConnectionAlreadyClosed_LeavesChannelFreeForNextProvider()
    {
        // A closed connection raises ConnectionClosed only once, before this handler could be added, so a channel
        // it took would never be released.
        ProviderRegistry registry = new();
        FakeConnection closed = new();
        FakeConnection next = new();
        closed.Dispose();
        _ = registry.TryRegister(7, closed);

        bool registered = registry.TryRegister(7, next);

        Assert.True(registered);
        Assert.True(registry.TryGetProvider(7, out IConnection? connection));
        Assert.Same(next, connection);
    }

    [Fact]
    public void TryRegister_WhenOwnerClosesWhileRegistering_AllowsNewOwner()
    {
        // The owner's TUNNEL_PROVIDE runs while the connection closes: the connection has already read its
        // ConnectionClosed handlers, so the handler the registry adds never runs, yet the connection is not disposed yet.
        ProviderRegistry registry = new();
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Connection owner = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        owner.ConnectionClosed += (_, _) => _ = registry.TryRegister(7, owner);
        owner.Dispose();
        FakeConnection replacement = new();

        bool registered = registry.TryRegister(7, replacement);

        Assert.True(registered);
        Assert.True(registry.TryGetProvider(7, out IConnection? connection));
        Assert.Same(replacement, connection);
    }

    [Fact]
    public void TryUnregister_WhenCallerIsNotOwner_LeavesChannelOwned()
    {
        ProviderRegistry registry = new();
        FakeConnection owner = new();
        FakeConnection other = new();
        _ = registry.TryRegister(7, owner);

        bool released = registry.TryUnregister(7, other);

        Assert.False(released);
        Assert.True(registry.TryGetProvider(7, out IConnection? connection));
        Assert.Same(owner, connection);
    }

    [Fact]
    public void TryRegister_WhileTheConnectionCloses_LeavesTheChannelFree()
    {
        ProviderRegistry registry = new();
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Connection owner = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        bool registered = true;
        owner.ConnectionClosed += (_, _) => registered = registry.TryRegister(7, owner);

        owner.Dispose();

        Assert.False(registered);
        Assert.False(registry.TryGetProvider(7, out _));
    }
}
