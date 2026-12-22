// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.WebSockets;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Connections;
using NSubstitute;

namespace Nalix.Network.Tests.Connections;

/// <summary>
/// Covers where <see cref="ConnectionEventArgs.Dispose"/> returns an instance. Joins the serial collection because it
/// observes which instance the shared pool hands out next.
/// </summary>
[Collection(TestCollections.AsyncCallback)]
public sealed class ConnectionEventArgsTests
{
    [Fact]
    public void Dispose_WithConnectionThatOwnsNoPool_ReturnsToSharedPoolOnce()
    {
        IBufferLease lease = Substitute.For<IBufferLease>();
        ConnectionEventArgs args = ObjectPoolManager.Shared.Get<ConnectionEventArgs>();
        args.Initialize(lease, Substitute.For<IConnection>());

        args.Dispose();
        args.Dispose();

        lease.Received(1).Dispose();
        ConnectionEventArgs first = ObjectPoolManager.Shared.Get<ConnectionEventArgs>();
        ConnectionEventArgs second = ObjectPoolManager.Shared.Get<ConnectionEventArgs>();
        _ = first.Should().BeSameAs(args, "the disposed instance must be back in the shared pool");
        _ = second.Should().NotBeSameAs(args, "a repeated dispose must not return the instance twice");

        ObjectPoolManager.Shared.Return(first);
        ObjectPoolManager.Shared.Return(second);
    }

    [Fact]
    public void Dispose_WithConnectionThatOwnsAPool_ReturnsToTheOwnerOnce()
    {
        using WebSocketConnection connection = new(
            Substitute.For<WebSocket>(), Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        ConnectionEventArgs args = connection.AcquireEventArgs();
        args.Initialize(connection);

        args.Dispose();
        args.Dispose();

        ConnectionEventArgs first = connection.AcquireEventArgs();
        ConnectionEventArgs second = connection.AcquireEventArgs();
        _ = first.Should().BeSameAs(args, "the instance must be back in the pool of its connection");
        _ = second.Should().NotBeSameAs(args, "a repeated dispose must not return the instance twice");

        first.Initialize(connection);
        first.Dispose();
        second.Initialize(connection);
        second.Dispose();
    }

    [Fact]
    public void Dispose_WithoutConnection_ReturnsNothing()
    {
        ConnectionEventArgs args = new();

        args.Dispose();

        ConnectionEventArgs next = ObjectPoolManager.Shared.Get<ConnectionEventArgs>();
        _ = next.Should().NotBeSameAs(args, "an instance that was never rented must not enter the pool");
        ObjectPoolManager.Shared.Return(next);
    }
}
