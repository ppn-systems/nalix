// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Listeners.Tcp;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

public sealed class TcpListenerAcceptContextOwnershipTests
{
    private sealed class StubTcpListener : TcpListenerBase
    {
        public StubTcpListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12349, protocol, hub, guard)
        {
        }
    }

    [Fact]
    public void InitializeConnection_WhenSocketOptionsFail_DoesNotReturnContextToPool()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        using StubTcpListener listener = new StubTcpListener(protocol, hub, guard);

        // A disposed socket makes InitializeOptions fail with ObjectDisposedException (peer reset race).
        Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Dispose();

        // A context created outside the pool can only ever appear in the pool if InitializeConnection returned it.
        // Renting a context from the shared pool here would be unreliable: if any earlier test left a duplicate entry
        // behind, two Get calls would hand out the same instance even though InitializeConnection never returned it.
        ObjectPoolManager pool = ObjectPoolManager.Shared;
        PooledAcceptContext context = new();

        listener.InitializeConnection(socket, context).Should().BeNull();

        // The caller (CreateConnectionAsync finally / accept callback) still owns the context
        // and returns it itself, so the pool must not already hold it.
        PooledAcceptContext other = pool.Get<PooledAcceptContext>();
        try
        {
            other.Should().NotBeSameAs(context, "a failed InitializeConnection must leave the return to its caller");
        }
        finally
        {
            pool.Return(other);
        }
    }

    [Fact]
    public void ProcessAcceptedSocket_WhenSocketOptionsThrow_ClosesSocketAndReleasesLimiterSlot()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        _ = guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using StubTcpListener listener = new StubTcpListener(protocol, hub, guard);

        // Setting TCP_NODELAY on a UDP socket fails with a SocketException whose error code InitializeOptions
        // does not swallow, so the exception escapes InitializeConnection before any connection owns the socket.
        using Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(IPAddress.Loopback, 9);
        PooledAcceptContext context = new();

        AcceptResult result = listener.ProcessAcceptedSocket(socket, context);

        result.Result.Should().Be(AcceptConnectionResult.Failed);
        socket.SafeHandle.IsClosed.Should().BeTrue("no connection took the socket, so the failed accept must close it");
        guard.Received(1).Release(Arg.Any<IPEndPoint>());
    }

    [Fact]
    public async Task BeginAcceptAsync_WhenClientConnectsBeforeAccept_ClearsIsAsyncPendingBeforeReturn()
    {
        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        listener.Listen(8);
        int port = ((System.Net.IPEndPoint)listener.LocalEndPoint!).Port;

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port);

        PooledAcceptContext context = new();
        using Socket accepted = await context.BeginAcceptAsync(listener);
        accepted.Dispose();

        context.IsAsyncPending.Should().BeFalse();
        context.ResetForPool();
    }
}
