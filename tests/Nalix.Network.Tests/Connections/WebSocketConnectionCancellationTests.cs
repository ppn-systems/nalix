// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Connections;

/// <summary>Cancelling the token given to <c>BeginReceive</c>, with no listener involved.</summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketConnectionCancellationTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task BeginReceive_WhenSharedTokenIsCancelledWithReadsPending_ClosesEveryConnection()
    {
        using Socket accept = WebSocketPair.Listen();
        using CancellationTokenSource shared = new();
        WebSocketPair[] pairs = [.. Enumerable.Range(0, 1000).Select(_ => WebSocketPair.Create(accept))];
        try
        {
            foreach (WebSocketPair pair in pairs)
            {
                pair.Receive(shared.Token);
            }

            await shared.CancelAsync();

            await Task.WhenAll(pairs.Select(p => p.Closed)).WaitAsync(s_timeout);
        }
        finally
        {
            foreach (WebSocketPair pair in pairs)
            {
                pair.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(40_000)] // Larger than the receive buffer: several reads.
    public async Task BeginReceive_WhenTokenIsCancelledInsideAnInlineHandler_SendsNormalClosure(int size)
    {
        using ConfigurationOptionsScope<NetworkWebSocketOptions> scope = new();
        scope.Options.MaxMessageSize = 1024 * 1024;
        using Socket accept = WebSocketPair.Listen();
        using CancellationTokenSource listener = new();
        using CancellationTokenSource deadline = new(s_timeout);
        using WebSocketPair pair = WebSocketPair.Create(accept);
        pair.OnFrame = listener.Cancel;
        pair.Receive(listener.Token);

        await pair.SendAsync(new byte[size], deadline.Token);
        WebSocketCloseStatus? status = await pair.ReadCloseAsync(deadline.Token);

        Assert.Equal(WebSocketCloseStatus.NormalClosure, status);
        await pair.Closed.WaitAsync(deadline.Token);
    }

    [Fact]
    public async Task BeginReceive_WhenTokenIsAlreadyCancelled_ClosesWithoutHandlingAnything()
    {
        using Socket accept = WebSocketPair.Listen();
        using CancellationTokenSource deadline = new(s_timeout);
        using WebSocketPair pair = WebSocketPair.Create(accept);
        await pair.SendAsync([1], deadline.Token);

        pair.Receive(new CancellationToken(canceled: true));

        Assert.True(pair.Closed.IsCompleted);
        Assert.Equal(0, pair.Frames);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, await pair.ReadCloseAsync(deadline.Token));
    }

    [Fact]
    public async Task BeginReceive_WhenTokenIsCancelledAtAnyPointBetweenReads_NeverMissesIt()
    {
        using Socket accept = WebSocketPair.Listen();
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));

        for (int round = 0; round < 500; round++)
        {
            using CancellationTokenSource listener = new();
            using WebSocketPair pair = WebSocketPair.Create(accept);
            pair.Receive(listener.Token);

            for (int i = 0; i < 8; i++)
            {
                await pair.SendAsync([1], deadline.Token);
            }

            Thread.SpinWait(Random.Shared.Next(2000));
            await listener.CancelAsync();

            await pair.Closed.WaitAsync(deadline.Token);
        }
    }

    [Fact]
    public async Task BeginReceive_WhenTokenIsCancelledBetweenTheChunksOfAMessage_AbortsWithoutReadingOn()
    {
        using CancellationTokenSource listener = new();
        using ChunkedWebSocket socket = new();
        using WebSocketConnection connection = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        using SpyBufferPool pool = SpyBufferPool.Install();

        // The first rent after the first chunk is the assembly buffer of the large message: between two reads.
        pool.OnRent = () =>
        {
            if (socket.Reads == 1)
            {
                listener.Cancel();
            }
        };

        ((IConnection)connection).Transport.BeginReceive(listener.Token);
        await socket.Released.WaitAsync(s_timeout);

        Assert.True(socket.Aborted);
        Assert.False(socket.SentClose);
        Assert.Equal(1, socket.Reads);
    }

    /// <summary>A peer whose message never ends: every read returns one more chunk of it.</summary>
    private sealed class ChunkedWebSocket : WebSocket
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;

        public int Reads { get; private set; }

        public bool Aborted { get; private set; }

        public bool SentClose { get; private set; }

        public Task Released => _released.Task;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            this.Aborted = true;
            _state = WebSocketState.Aborted;
        }

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            // Stops a connection that reads on, so that the test fails instead of looping.
            this.Reads++;
            return new(new ValueWebSocketReceiveResult(16, this.Reads < 3 ? WebSocketMessageType.Binary : WebSocketMessageType.Close, endOfMessage: false));
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            this.SentClose = true;
            return Task.CompletedTask;
        }

        public override void Dispose() => _released.TrySetResult();
    }
}
