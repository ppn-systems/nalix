// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.WebSockets;
using System.Threading;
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
    public void Dispose_FromTwoThreadsAtOnce_ReleasesTheLeaseOnce()
    {
        const int Rounds = 100_000;
        using WebSocketConnection connection = new(
            Substitute.For<WebSocket>(), Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        IBufferLease lease = Substitute.For<IBufferLease>();
        int released = 0;
        lease.When(static l => l.Dispose()).Do(_ => Interlocked.Increment(ref released));
        ConnectionEventArgs args = null!;
        int round = 0;
        int finished = 0;

        // The second thread spins on the round number, so both calls start as close together as the machine allows.
        Thread other = new(() =>
        {
            SpinWait spin = default;
            for (int next = 1; next <= Rounds; next++)
            {
                while (Volatile.Read(ref round) < next)
                {
                    spin.SpinOnce(sleep1Threshold: -1);
                }

                args.Dispose();
                Volatile.Write(ref finished, next);
            }
        })
        { IsBackground = true };
        other.Start();

        for (int next = 1; next <= Rounds; next++)
        {
            args = connection.AcquireEventArgs();
            args.Initialize(lease, connection);
            Volatile.Write(ref round, next);
            args.Dispose();

            SpinWait spin = default;
            while (Volatile.Read(ref finished) < next)
            {
                spin.SpinOnce(sleep1Threshold: -1);
            }
        }

        other.Join();

        _ = released.Should().Be(Rounds);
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
