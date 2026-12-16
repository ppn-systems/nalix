// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerAcceptContextOwnershipTests
{
    private sealed class StubWebSocketListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(12350, "/ws/", protocol, hub, guard);

    [Fact]
    public void ProcessAcceptedSocket_WhenPendingUpgradesAreAtTheCap_DoesNotReturnContextToPool()
    {
        NetworkWebSocketOptions wsOpts = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        int originalCap = wsOpts.MaxPendingUpgrades;
        wsOpts.MaxPendingUpgrades = 1;

        List<Socket> sockets = [];
        try
        {
            IConnectionGuard guard = Substitute.For<IConnectionGuard>();
            guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
            using StubWebSocketListener listener = new(Substitute.For<IProtocol>(), Substitute.For<IConnectionHub>(), guard);

            using Socket server = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            server.Listen(4);
            int port = ((IPEndPoint)server.LocalEndPoint!).Port;

            Socket AcceptOne()
            {
                Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                sockets.Add(client);
                client.Connect(IPAddress.Loopback, port);
                Socket accepted = server.Accept();
                sockets.Add(accepted);
                return accepted;
            }

            // The first upgrade takes the only pending slot.
            listener.ProcessAcceptedSocket(AcceptOne(), new PooledAcceptContext()).Result
                .Should().Be(AcceptConnectionResult.Pending);

            // A context created outside the pool can only ever appear in the pool if ProcessAcceptedSocket returned it.
            PooledAcceptContext context = new();
            listener.ProcessAcceptedSocket(AcceptOne(), context).Result
                .Should().Be(AcceptConnectionResult.RejectedByLimiter);

            // The caller (CreateConnectionAsync finally / accept callback) returns the context for a rejected socket,
            // so the pool must not already hold it, or the same instance ends up in the pool twice. The pool may hold
            // preallocated contexts, so drain everything it has (plus a thread-local slot or two) before looking.
            ObjectPoolManager pool = ObjectPoolManager.Shared;
            int available = (int)pool.GetTypeInfo<PooledAcceptContext>()["AvailableCount"];
            List<PooledAcceptContext> rented = [];
            try
            {
                for (int i = 0; i < available + 8; i++)
                {
                    rented.Add(pool.Get<PooledAcceptContext>());
                }

                rented.Should().NotContain(context, "a rejected upgrade must leave the return to its caller");
            }
            finally
            {
                foreach (PooledAcceptContext c in rented)
                {
                    pool.Return(c);
                }
            }
        }
        finally
        {
            foreach (Socket s in sockets)
            {
                s.Dispose();
            }

            wsOpts.MaxPendingUpgrades = originalCap;
        }
    }
}
