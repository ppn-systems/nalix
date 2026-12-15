// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Buffers;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Xunit;

namespace Nalix.Network.Tests.Connections;

/// <summary>
/// A send that is still in flight when the peer resets the connection ends like a send that hits a closed peer
/// synchronously: the TCP transport swallows <c>PeerClosed</c>/<c>Aborted</c> instead of throwing.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionSendPeerResetTests : IDisposable
{
    private readonly List<IDisposable> _resources = [];

    public void Dispose()
    {
        foreach (IDisposable resource in _resources)
        {
            try { resource.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    [Fact]
    public async Task SendAsync_PeerResetsWhileSendIsPending_CompletesWithoutException()
    {
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int originalTimeout = options.SendTimeoutMs;
        options.SendTimeoutMs = 0;
        try
        {
            (Connection connection, Socket client) = this.CreateConnectionPair();
            byte[] payload = new byte[8_192];

            Task pending = await FillUntilPendingAsync(() => connection.Transport.SendAsync(payload));
            ResetPeer(client);

            Func<Task> act = () => pending.WaitAsync(TimeSpan.FromSeconds(10));
            _ = await act.Should().NotThrowAsync();
        }
        finally
        {
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task SendAsyncCore_LeaseWithHeadroomPeerResetsWhileSendIsPending_CompletesWithoutException()
    {
        EnsureRegistered();

        (Connection connection, Socket client) = this.CreateConnectionPair();
        using BufferLease lease = BufferLease.Rent(8_192, zeroOnDispose: false, BufferLease.TransportHeadroom);
        lease.CommitLength(8_192);
        IConnection.ITransport transport = connection.Transport;

        Task pending = await FillUntilPendingAsync(() => transport.SendAsyncCore(lease, CancellationToken.None));
        ResetPeer(client);

        Func<Task> act = () => pending.WaitAsync(TimeSpan.FromSeconds(10));
        _ = await act.Should().NotThrowAsync();
    }

    // The client never reads, so the server's socket write stops completing synchronously once the buffers fill up.
    private static async Task<Task> FillUntilPendingAsync(Func<ValueTask> send)
    {
        for (int i = 0; i < 2_000; i++)
        {
            ValueTask vt = send();
            if (!vt.IsCompleted)
            {
                return vt.AsTask();
            }

            await vt;
        }

        throw new InvalidOperationException("The socket write never blocked.");
    }

    // Closing with a zero linger timeout (and unread data) makes the client send RST, so the server's pending write fails.
    private static void ResetPeer(Socket client)
    {
        client.LingerState = new LingerOption(true, 0);
        client.Close();
    }

    private static void EnsureRegistered()
    {
        InstanceManager.Instance.Register<ILogger>(NullLogger.Instance);
        _ = ConfigurationManager.Instance.Get<Nalix.Framework.Options.ObjectPoolOptions>();
        _ = InstanceManager.Instance.GetOrCreateInstance<BufferPoolManager>();
        InstanceManager.Instance.Register<Nalix.Abstractions.IObjectPoolManager>(ObjectPoolManager.Shared);
        InstanceManager.Instance.Register<ObjectPoolManager>(ObjectPoolManager.Shared);
    }

    private (Connection Connection, Socket Client) CreateConnectionPair()
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(listener);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        _resources.Add(client);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);

        Socket server = listener.Accept();
        _resources.Add(server);
        server.SendBufferSize = 4096;

        Connection connection = new(server, new StubOpCodeExtractor());
        _resources.Add(connection);
        return (connection, client);
    }

    private sealed class StubOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
