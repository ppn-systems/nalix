// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.Framework.Memory.Objects;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

[Collection(TestCollections.RealServer)]
public sealed class DatagramSessionTicketTests
{
    [Fact]
    public async Task ConnectAsync_WhenTicketRefused_ReturnsTicketResponseToPool()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        IObjectPoolManager? previous = PacketRegistry.Manager;
        using ObjectPoolManager pools = new();
        PacketRegistry.Configure(pools);

        try
        {
            using RefusingStreamSession stream = new();
            using DatagramSession session = new(stream);

            NetworkException error = await Assert.ThrowsAsync<NetworkException>(
                () => session.ConnectAsync(ct: TestContext.Current.CancellationToken));

            Assert.Contains("refused", error.Message, StringComparison.Ordinal);
            Assert.Equal(0L, (long)pools.GetTypeInfo<DatagramTicket>()["Outstanding"]);
        }
        finally
        {
            PacketRegistry.Configure(previous);
        }
    }

    [Fact]
    public async Task ConnectAsync_WhenTicketMaxMessageSizeExceedsDefaultSendQueue_BuildsEngine()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        // A UDP sink that never answers: the session gets as far as waiting for the server's first datagram.
        using Socket sink = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        ushort port = (ushort)((IPEndPoint)sink.LocalEndPoint!).Port;

        // 8 MiB is above the 4 MiB default per-channel send queue, yet valid on a server that sizes its own queue for
        // it; the per-channel and total receive budgets are large enough for such a message.
        const int MaxMessageSize = 8 * 1024 * 1024;
        DatagramTicketInfo ticket = new(
            ConnectionId: 42, Nonce: 7, Port: port, ExpiresInSeconds: 1, IdleTimeoutMs: 15_000,
            MaxMessageSize: MaxMessageSize, ChannelCount: 8,
            ReceiveBufferBytes: 4L * MaxMessageSize, ChannelReceiveBufferBytes: 2L * MaxMessageSize);

        using GrantingStreamSession stream = new(ticket);
        using DatagramSession session = new(stream);

        NetworkException error = await Assert.ThrowsAsync<NetworkException>(
            () => session.ConnectAsync(ct: TestContext.Current.CancellationToken));

        // The session engine was built and the connect timed out on the silent server, instead of the engine
        // rejecting options whose send queue cannot hold the ticket's largest message.
        Assert.IsNotType<ValidationException>(error.InnerException);
        Assert.Contains("ticket expired", error.Message, StringComparison.Ordinal);
    }

    /// <summary>A stream session that answers every ticket request with the given grant.</summary>
    private sealed class GrantingStreamSession(DatagramTicketInfo ticket) : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnDisconnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<IBufferLease>? OnMessageReceived;

        public override event EventHandler<Exception>? OnError
        {
            add { }
            remove { }
        }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendAsync(packet, null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            if (packet is DatagramTicket { Stage: DatagramTicketStage.REQUEST })
            {
                DatagramTicket reply = new();
                reply.InitializeResponse(ticket);
                using BufferLease lease = BufferLease.CopyFrom(reply.Serialize());
                OnMessageReceived?.Invoke(this, lease);
            }

            return Task.CompletedTask;
        }

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }

    /// <summary>A stream session that answers every ticket request with a refusal.</summary>
    private sealed class RefusingStreamSession : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnDisconnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<IBufferLease>? OnMessageReceived;

        public override event EventHandler<Exception>? OnError
        {
            add { }
            remove { }
        }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendAsync(packet, null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            if (packet is DatagramTicket { Stage: DatagramTicketStage.REQUEST })
            {
                DatagramTicket reply = new();
                reply.InitializeRefusal(ProtocolReason.TEMPORARY_FAILURE);
                using BufferLease lease = BufferLease.CopyFrom(reply.Serialize());
                OnMessageReceived?.Invoke(this, lease);
            }

            return Task.CompletedTask;
        }

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }
}
