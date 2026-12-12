// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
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
