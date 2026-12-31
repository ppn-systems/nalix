// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Memory;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Connections;

/// <summary>
/// <see cref="NetworkWebSocketOptions.SendTimeoutMs"/> on the way packets take: the send lock, then
/// <see cref="IConnection.ITransport.SendAsyncCore(ReadOnlyMemory{byte}, CancellationToken)"/>.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketPacketSendTimeoutTests : IDisposable
{
    private const int TimeoutMs = 200;

    // More than the socket buffers of both ends hold, so the write waits for the peer to read.
    private const int BlockingSize = 32 * 1024 * 1024;

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(20);

    private readonly ConfigurationOptionsScope<NetworkWebSocketOptions> _options = new();
    private readonly Socket _accept = WebSocketPair.Listen();

    public void Dispose()
    {
        _accept.Dispose();
        _options.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsyncCore_WhenThePeerDoesNotRead_TimesOutAndClosesTheConnection(bool receiving)
    {
        _options.Options.SendTimeoutMs = TimeoutMs;
        using WebSocketPair pair = WebSocketPair.Create(_accept);
        IConnection.ITransport transport = ((IConnection)pair.Connection).Transport;
        if (receiving)
        {
            pair.Receive(CancellationToken.None);
        }

        Task send = transport.SendAsyncCore(new byte[BlockingSize], CancellationToken.None).AsTask();

        TimeoutException error = await Assert.ThrowsAsync<TimeoutException>(() => send.WaitAsync(s_deadline));
        Assert.Contains("WebSocket send", error.Message, StringComparison.Ordinal);
        if (receiving)
        {
            await pair.Closed.WaitAsync(s_deadline);
        }
        else
        {
            Assert.Equal(WebSocketState.Aborted, pair.Connection.WebSocket.State);
        }
    }

    [Fact]
    public async Task SendAsyncCore_WhenThePeerDoesNotReadABatch_TimesOut()
    {
        _options.Options.SendTimeoutMs = TimeoutMs;
        using WebSocketPair pair = WebSocketPair.Create(_accept);
        IConnection.ITransport transport = ((IConnection)pair.Connection).Transport;
        using BufferLease first = BufferLease.CopyFrom(new byte[8]);
        using BufferLease second = BufferLease.CopyFrom(new byte[BlockingSize]);
        IBufferLease[] frames = [first, second];

        Task send = transport.SendAsyncCore(frames, CancellationToken.None).AsTask();

        TimeoutException error = await Assert.ThrowsAsync<TimeoutException>(() => send.WaitAsync(s_deadline));
        Assert.Contains("WebSocket send", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsyncCore_WhenThePeerReadsInTime_KeepsTheConnectionUsable()
    {
        _options.Options.SendTimeoutMs = (int)s_deadline.TotalMilliseconds;
        using WebSocketPair pair = WebSocketPair.Create(_accept);
        IConnection.ITransport transport = ((IConnection)pair.Connection).Transport;

        for (int round = 0; round < 2; round++)
        {
            Task send = transport.SendAsyncCore(new byte[BlockingSize], CancellationToken.None).AsTask();
            Assert.False(send.IsCompleted);

            Assert.Equal(BlockingSize, await ReadMessageAsync(pair.Client).WaitAsync(s_deadline));
            await send.WaitAsync(s_deadline);
        }

        Assert.Equal(WebSocketState.Open, pair.Connection.WebSocket.State);
    }

    [Fact]
    public async Task SendAsyncCore_WhenTheCallerCancels_ThrowsOperationCanceledException()
    {
        _options.Options.SendTimeoutMs = (int)s_deadline.TotalMilliseconds;
        using WebSocketPair pair = WebSocketPair.Create(_accept);
        IConnection.ITransport transport = ((IConnection)pair.Connection).Transport;
        using CancellationTokenSource caller = new();

        Task send = transport.SendAsyncCore(new byte[BlockingSize], caller.Token).AsTask();
        await caller.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(s_deadline));
    }

    [Fact]
    public async Task AcquireSendLockAsync_WhenTheLockStaysHeld_TimesOutAndLeavesTheLockIntact()
    {
        _options.Options.SendTimeoutMs = TimeoutMs;
        _options.Options.MaxPendingSends = 1;
        using WebSocketPair pair = WebSocketPair.Create(_accept);
        IConnection.ITransport transport = ((IConnection)pair.Connection).Transport;
        IAsyncDisposable held = await transport.AcquireSendLockAsync();

        // Twice: a send that gave up must not count as pending any more.
        for (int i = 0; i < 2; i++)
        {
            _ = await Assert.ThrowsAsync<TimeoutException>(() => transport.AcquireSendLockAsync().AsTask().WaitAsync(s_deadline));
        }

        Assert.False(pair.Connection.IsDisposed);
        await held.DisposeAsync();
        IAsyncDisposable next = await transport.AcquireSendLockAsync();
        await next.DisposeAsync();
    }

    private static async Task<long> ReadMessageAsync(WebSocket client)
    {
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        ValueWebSocketReceiveResult result;
        do
        {
            result = await client.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
            total += result.Count;
        }
        while (!result.EndOfMessage);
        return total;
    }
}
