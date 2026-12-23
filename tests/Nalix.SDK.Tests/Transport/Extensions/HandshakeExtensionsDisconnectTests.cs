// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed class HandshakeExtensionsDisconnectTests
{
    public HandshakeExtensionsDisconnectTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task HandshakeAsync_WhenConnectionDropsAfterSessionInit_ThrowsNetworkException()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();
        session.Options.ServerPublicKey = new string('0', 64);
        session.Options.ConnectTimeoutMillis = 30_000;

        Task handshake = session.HandshakeAsync().AsTask();
        InvalidOperationException disconnect = new("connection reset");

        session.RaiseDisconnect(disconnect);

        NetworkException ex = await Assert.ThrowsAsync<NetworkException>(() => handshake)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("Disconnected while waiting for SessionChallenge.", ex.Message);
        Assert.Same(disconnect, ex.InnerException);
    }

    [Fact]
    public async Task HandshakeAsync_WhenTcpPeerClosesAfterSessionInit_ThrowsNetworkException()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            Task peer = CloseAfterSessionInitAsync(listener);

            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = port,
                ServerPublicKey = new string('0', 64),
                AutoReconnectEnabled = false,
                ConnectTimeoutMillis = 30_000
            });

            await session.ConnectAsync();

            NetworkException ex = await Assert.ThrowsAsync<NetworkException>(() => session.HandshakeAsync().AsTask())
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal("Disconnected while waiting for SessionChallenge.", ex.Message);

            await peer.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task HandshakeAsync_WhenConnectionDrops_RemovesDisconnectHandler()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();
        session.Options.ServerPublicKey = new string('0', 64);
        session.Options.ConnectTimeoutMillis = 30_000;

        // The session's own reconnect supervisor is subscribed from construction; count only what the handshake adds.
        int baseline = session.DisconnectHandlerCount;

        Task handshake = session.HandshakeAsync().AsTask();
        Assert.Equal(baseline + 1, session.DisconnectHandlerCount);

        session.RaiseDisconnect(new InvalidOperationException("connection reset"));

        _ = await Assert.ThrowsAsync<NetworkException>(() => handshake)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(baseline, session.DisconnectHandlerCount);
    }

    [Fact]
    public async Task HandshakeAsync_WhenSessionDropsDuringSend_ThrowsNetworkException()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();
        session.Options.ServerPublicKey = new string('0', 64);
        session.Options.ConnectTimeoutMillis = 30_000;

        // The session reports itself down while SESSION_INIT is being sent, without raising OnDisconnected.
        session.BeforeSend = () => session.Connected = false;

        NetworkException ex = await Assert.ThrowsAsync<NetworkException>(() => session.HandshakeAsync().AsTask())
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal("Disconnected while waiting for SessionChallenge.", ex.Message);
    }

    [Fact]
    public async Task HandshakeAsync_WhenSendThrowsAfterDisconnect_ThrowsSendException()
    {
        using RaisableFakeSession session = new();
        session.EnsureRegistry();
        session.Options.ServerPublicKey = new string('0', 64);
        session.Options.ConnectTimeoutMillis = 30_000;

        // The disconnect faults the wait, then the send itself fails. The caller must see the send's exception.
        InvalidOperationException sendFailure = new("send failed");
        session.BeforeSend = () =>
        {
            session.RaiseDisconnect(new InvalidOperationException("connection reset"));
            throw sendFailure;
        };

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => session.HandshakeAsync().AsTask())
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Same(sendFailure, thrown);
    }

    /// <summary>Accepts one client, reads its SESSION_INIT, then closes the connection.</summary>
    private static async Task CloseAfterSessionInitAsync(TcpListener listener)
    {
        using Socket accepted = await listener.AcceptSocketAsync();
        byte[] firstByte = new byte[1];
        _ = await accepted.ReceiveAsync(firstByte, SocketFlags.None);
        accepted.Shutdown(SocketShutdown.Both);
    }
}
