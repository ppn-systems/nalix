// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security.Datagram;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

[Collection(TestCollections.RealServer)]
public sealed class DatagramSessionRemoteCloseTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ConnectAsync_WhenServerClosesBeforeTheSessionIsEstablished_FailsWithTheCloseReasonWithoutRaisingOnDisconnected()
    {
        using FakeDatagramServer server = new();
        using GrantingStreamSession stream = new(server.Ticket);
        using DatagramSession session = new(stream);
        int disconnects = 0;
        session.OnDisconnected += (_, _) => Interlocked.Increment(ref disconnects);

        Stopwatch elapsed = Stopwatch.StartNew();
        Task connect = session.ConnectAsync(ct: TestContext.Current.CancellationToken);

        // The server refuses the session as soon as the client's first datagram reaches it.
        EndPoint client = await server.ReceiveAsync(accept: false);
        server.CloseAndFlush(client, "refused");

        NetworkException error = await Assert.ThrowsAsync<NetworkException>(() => connect.WaitAsync(s_timeout, TestContext.Current.CancellationToken));

        // The close is reported as such, at once, instead of as a ticket that expired after its whole lifetime.
        Assert.Contains("closed", error.Message, StringComparison.Ordinal);
        Assert.Contains("refused", error.Message, StringComparison.Ordinal);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(server.Ticket.ExpiresInSeconds), $"ConnectAsync took {elapsed.Elapsed}.");
        Assert.False(session.IsConnected);

        // No OnConnected was raised, so no OnDisconnected may follow it.
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref disconnects));
    }

    [Fact]
    public async Task OnDisconnected_WhenServerClosesAnEstablishedSession_IsRaisedWithTheCloseReason()
    {
        using FakeDatagramServer server = new();
        using GrantingStreamSession stream = new(server.Ticket);
        using DatagramSession session = new(stream);
        TaskCompletionSource<Exception> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnDisconnected += (_, ex) => disconnected.TrySetResult(ex);

        Task connect = session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        EndPoint client = await server.ReceiveAsync(accept: true);
        server.SendMessageAndFlush(client);
        await connect.WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        Assert.True(session.IsConnected);

        server.CloseAndFlush(client, "bye");

        Exception error = await disconnected.Task.WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        Assert.Contains("bye", error.InnerException?.Message ?? error.Message, StringComparison.Ordinal);
        Assert.False(session.IsConnected);
    }

    [Fact]
    public async Task ConnectAsync_AfterAnOnErrorHandlerEndedTheSession_DeliversMessagesAgain()
    {
        using FakeDatagramServer first = new();
        using FakeDatagramServer second = new();
        using GrantingStreamSession stream = new(first.Ticket);
        using DatagramSession session = new(stream);
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnDisconnected += (_, _) => disconnected.TrySetResult();
        session.OnMessageReceived += (_, _) =>
        {
            if (!disconnected.Task.IsCompleted)
            {
                throw new InvalidOperationException("The message handler failed.");
            }

            _ = received.TrySetResult();
        };
        session.OnError += static (_, _) => throw new InvalidOperationException("The OnError handler failed.");

        Task connect = session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        first.SendMessageAndFlush(await first.ReceiveAsync(accept: true));
        await connect.WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        await disconnected.Task.WaitAsync(s_timeout, TestContext.Current.CancellationToken);

        stream.Ticket = second.Ticket;
        connect = session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        second.SendMessageAndFlush(await second.ReceiveAsync(accept: true));

        await connect.WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        await received.Task.WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        Assert.True(session.IsConnected);
    }

    /// <summary>One server side of a datagram session, driven by hand over a loopback UDP socket.</summary>
    private sealed class FakeDatagramServer : IDisposable, IDatagramEngineHandler
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly DatagramEngine _engine;
        private readonly byte[] _buffer = new byte[DatagramEngine.MaxDatagramSize + 1];

        public FakeDatagramServer()
        {
            if (!PacketRegistry.IsBuilt)
            {
                PacketRegistry.Build();
            }

            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            DatagramEngineOptions options = new();
            this.Ticket = new DatagramTicketInfo(
                ConnectionId: 42, Nonce: 7, Port: (ushort)((IPEndPoint)_socket.LocalEndPoint!).Port, ExpiresInSeconds: 10,
                IdleTimeoutMs: options.IdleTimeoutMs, MaxMessageSize: options.MaxMessageSize, ChannelCount: (byte)options.ChannelCount,
                ReceiveBufferBytes: options.ReceiveBufferBytes, ChannelReceiveBufferBytes: options.ChannelReceiveBufferBytes);

            // The client derives its keys from the stream session's secret (zero here) and the ticket nonce.
            Span<byte> nonce = stackalloc byte[DatagramKeySchedule.TicketNonceSize];
            _ = BitConverter.TryWriteBytes(nonce, (ulong)this.Ticket.Nonce);
            _ = BitConverter.TryWriteBytes(nonce[8..], (ulong)(this.Ticket.Nonce >> 64));
            _engine = new DatagramEngine(
                options, new DatagramPeerLimits(options.ReceiveBufferBytes, options.ChannelReceiveBufferBytes),
                ChaCha20Poly1305DatagramProtection.Create(default, this.Ticket.ConnectionId, nonce, isServer: true),
                this.Ticket.ConnectionId, isServer: true, this, DatagramEngine.NowMicros());
        }

        public DatagramTicketInfo Ticket { get; }

        /// <summary>Waits for the client's first datagram; <paramref name="accept"/> feeds it to the engine.</summary>
        public async Task<EndPoint> ReceiveAsync(bool accept)
        {
            SocketReceiveFromResult result = await _socket.ReceiveFromAsync(_buffer.AsMemory(), new IPEndPoint(IPAddress.Any, 0))
                .AsTask().WaitAsync(s_timeout);
            if (accept)
            {
                Assert.True(_engine.Receive(_buffer.AsSpan(0, result.ReceivedBytes), result.RemoteEndPoint.Serialize(), DatagramEngine.NowMicros()));
            }

            return result.RemoteEndPoint;
        }

        public void SendMessageAndFlush(EndPoint client)
        {
            using Control control = new();
            control.Initialize(ControlType.PONG);
            Assert.True(_engine.TrySend(control.Serialize(), DeliveryMethod.ReliableOrdered, 0, 0, DatagramEngine.NowMicros()));
            this.Flush(client);
        }

        public void CloseAndFlush(EndPoint client, string reason)
        {
            _engine.Close(DatagramCloseCode.ApplicationError, reason, DatagramEngine.NowMicros(), applicationCode: 1);
            this.Flush(client);
        }

        public void OnMessage(BufferLease message, DeliveryMethod method, byte channel) => message.Dispose();

        public void OnClosed(DatagramCloseCode code, ulong applicationCode, string reason, bool remote)
        {
        }

        public void Dispose()
        {
            _engine.Dispose();
            _socket.Dispose();
        }

        private void Flush(EndPoint client)
        {
            byte[] datagram = new byte[DatagramEngine.MaxDatagramSize];
            int length;
            while ((length = _engine.Poll(datagram, DatagramEngine.NowMicros(), out _)) > 0)
            {
                _ = _socket.SendTo(datagram.AsSpan(0, length), SocketFlags.None, client);
            }
        }
    }

    /// <summary>A stream session that answers every ticket request with the given grant.</summary>
    private sealed class GrantingStreamSession(DatagramTicketInfo ticket) : TransportSession
    {
        public DatagramTicketInfo Ticket { get; set; } = ticket;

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
                reply.InitializeResponse(this.Ticket);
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
