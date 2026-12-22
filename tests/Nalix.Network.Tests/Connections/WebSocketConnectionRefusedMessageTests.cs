// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Framework.Injection;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Connections;

[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketConnectionRefusedMessageTests : IDisposable
{
    private readonly ConfigurationOptionsScope<NetworkWebSocketOptions> _options = new();

    private sealed class StubOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    /// <summary>Serves the queued reads in order, then a close; records the close status this side sent.</summary>
    private sealed class QueuedWebSocket : WebSocket
    {
        private readonly Queue<(byte[] Data, WebSocketMessageType Type, bool EndOfMessage)> _reads = new();

        public WebSocketCloseStatus? SentCloseStatus { get; private set; }

        public void Enqueue(byte[] data, WebSocketMessageType type, bool endOfMessage) => _reads.Enqueue((data, type, endOfMessage));

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;

        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            this.SentCloseStatus ??= closeStatus;
            return Task.CompletedTask;
        }

        public override void Dispose() { }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!_reads.TryDequeue(out (byte[] Data, WebSocketMessageType Type, bool EndOfMessage) read))
            {
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }

            read.Data.AsSpan().CopyTo(buffer);
            return Task.FromResult(new WebSocketReceiveResult(read.Data.Length, read.Type, read.EndOfMessage));
        }
    }

    public void Dispose()
    {
        _options.Dispose();
        InstanceManager.Instance.Clear(dispose: false);
    }

    /// <summary>Starts receiving and returns PacketsDropped as the close handlers (the hub among them) read it.</summary>
    private static async Task<(long Dropped, WebSocketCloseStatus? Status)> ReceiveUntilClosedAsync(QueuedWebSocket socket)
    {
        using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 8080));

        TaskCompletionSource<long> closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionClosed += (_, args) => closed.TrySetResult(((IConnectionTrafficMetrics)args.Connection).PacketsDropped);

        connection.Transport.BeginReceive(TestContext.Current.CancellationToken);
        long dropped = await closed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        return (dropped, socket.SentCloseStatus);
    }

    [Fact]
    public async Task BeginReceive_WhenAMessageInOneReadExceedsMaxMessageSize_CountsItAsDropped()
    {
        _options.Options.MaxMessageSize = 8;
        using QueuedWebSocket socket = new();
        socket.Enqueue(new byte[16], WebSocketMessageType.Binary, endOfMessage: true);

        (long dropped, WebSocketCloseStatus? status) = await ReceiveUntilClosedAsync(socket);

        status.Should().Be(WebSocketCloseStatus.MessageTooBig);
        dropped.Should().Be(1);
    }

    [Fact]
    public async Task BeginReceive_WhenAMessageInSeveralReadsExceedsMaxMessageSize_CountsItAsDropped()
    {
        _options.Options.MaxMessageSize = 24;
        using QueuedWebSocket socket = new();
        socket.Enqueue(new byte[16], WebSocketMessageType.Binary, endOfMessage: false);
        socket.Enqueue(new byte[16], WebSocketMessageType.Binary, endOfMessage: true);

        (long dropped, WebSocketCloseStatus? status) = await ReceiveUntilClosedAsync(socket);

        status.Should().Be(WebSocketCloseStatus.MessageTooBig);
        dropped.Should().Be(1);
    }

    [Fact]
    public async Task BeginReceive_WhenATextMessageArrives_CountsItAsDropped()
    {
        using QueuedWebSocket socket = new();
        socket.Enqueue(new byte[16], WebSocketMessageType.Text, endOfMessage: true);

        (long dropped, WebSocketCloseStatus? status) = await ReceiveUntilClosedAsync(socket);

        status.Should().Be(WebSocketCloseStatus.InvalidMessageType);
        dropped.Should().Be(1);
    }

    [Fact]
    public async Task BeginReceive_WhenTheMessageIsAtMaxMessageSize_DoesNotCountADrop()
    {
        _options.Options.MaxMessageSize = 32;
        using QueuedWebSocket socket = new();
        socket.Enqueue(new byte[16], WebSocketMessageType.Binary, endOfMessage: false);
        socket.Enqueue(new byte[16], WebSocketMessageType.Binary, endOfMessage: true);

        (long dropped, WebSocketCloseStatus? status) = await ReceiveUntilClosedAsync(socket);

        status.Should().Be(WebSocketCloseStatus.NormalClosure);
        dropped.Should().Be(0);
    }
}
