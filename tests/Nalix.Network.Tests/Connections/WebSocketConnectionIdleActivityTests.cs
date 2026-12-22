// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Framework.Injection;
using Nalix.Network.Connections;
using Xunit;

namespace Nalix.Network.Tests.Connections;

[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketConnectionIdleActivityTests : IDisposable
{
    private sealed class StubOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    /// <summary>
    /// Serves the queued chunks in order, then a close. <see cref="BeforeReceive"/> runs at the start of every
    /// receive with the number of receives that came before it.
    /// </summary>
    private sealed class ChunkedWebSocket : WebSocket
    {
        private readonly Queue<(byte[] Data, bool EndOfMessage)> _chunks = new();
        private int _receives;
        private WebSocketState _state = WebSocketState.Open;

        public Action<int>? BeforeReceive { get; set; }

        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Enqueue(byte[] data, bool endOfMessage) => _chunks.Enqueue((data, endOfMessage));

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            this.BeforeReceive?.Invoke(_receives++);

            if (!_chunks.TryDequeue(out (byte[] Data, bool EndOfMessage) chunk))
            {
                _state = WebSocketState.CloseReceived;
                _ = this.Drained.TrySetResult();
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }

            chunk.Data.AsSpan().CopyTo(buffer);
            return Task.FromResult(new WebSocketReceiveResult(chunk.Data.Length, WebSocketMessageType.Binary, chunk.EndOfMessage));
        }
    }

    public void Dispose() => InstanceManager.Instance.Clear(dispose: false);

    [Fact]
    public async Task BeginReceive_WhenAMessageArrivesInSeveralChunks_EachChunkRefreshesLastPingTime()
    {
        using ChunkedWebSocket socket = new();
        socket.Enqueue(new byte[16], endOfMessage: false);
        socket.Enqueue(new byte[16], endOfMessage: false);
        socket.Enqueue(new byte[16], endOfMessage: true);

        using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 8080));

        long afterSecondChunk = -1;
        socket.BeforeReceive = receives =>
        {
            if (receives == 1)
            {
                // The first chunk has been read; pretend it arrived long ago.
                connection.LastPingTime = 0;
            }
            else if (receives == 2)
            {
                // The second chunk of the same message has been read.
                afterSecondChunk = connection.LastPingTime;
            }
        };

        connection.Transport.BeginReceive(TestContext.Current.CancellationToken);
        await socket.Drained.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        afterSecondChunk.Should().BeGreaterThan(0, "a chunk of a message being assembled is activity for the idle timeout");
    }

    [Fact]
    public async Task BeginReceive_WhenAWholeMessageArrivesInOneRead_RefreshesLastPingTime()
    {
        using ChunkedWebSocket socket = new();
        socket.Enqueue(new byte[16], endOfMessage: true);

        using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 8080));
        connection.LastPingTime = 0;

        long afterMessage = -1;
        socket.BeforeReceive = receives =>
        {
            if (receives == 1)
            {
                afterMessage = connection.LastPingTime;
            }
        };

        connection.Transport.BeginReceive(TestContext.Current.CancellationToken);
        await socket.Drained.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        afterMessage.Should().BeGreaterThan(0);
    }
}
