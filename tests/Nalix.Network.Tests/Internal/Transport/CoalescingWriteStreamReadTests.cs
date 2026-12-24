// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

/// <summary>The read side of <see cref="CoalescingWriteStream"/>, under a real server-side WebSocket.</summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class CoalescingWriteStreamReadTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(3000)]
    [InlineData(1)]
    public async Task ReadAsync_WhenBytesArriveInRandomPieces_DeliversEveryMessageInOrder(int maxDelivery)
    {
        int[] sizes = [1, 64, 64, 64, 125, 126, 1000, 1, 4096, 8191, 8192, 8193, 100_000, 64, 65_535, 65_536, 2, 1];
        Random random = new(maxDelivery);
        byte[][] messages = [.. sizes.Select(size => Payload(random, size))];
        byte[] wire = Wire(messages, thenClose: true);

        using SpyBufferPool pool = SpyBufferPool.Install();
        using Peer peer = new(maxDelivery);
        using CancellationTokenSource deadline = new(s_timeout);

        Task send = SendInPiecesAsync(peer.Client, wire, random, deadline.Token);
        List<byte[]> received = await peer.ReadToCloseAsync(deadline.Token);
        await send;

        Assert.Equal(messages.Length, received.Count);
        Assert.All(messages.Zip(received), pair => Assert.True(pair.First.AsSpan().SequenceEqual(pair.Second)));
        Assert.Equal(0, pool.Outstanding);
    }

    [Fact]
    public async Task ReadAsync_WhenManyMessagesAreWaiting_TakesThemInFewSocketReads()
    {
        byte[][] messages = [.. Enumerable.Range(0, 500).Select(i => Payload(new Random(i), 64))];
        using Peer peer = new(int.MaxValue);
        using CancellationTokenSource deadline = new(s_timeout);
        await peer.Client.SendAsync(Wire(messages, thenClose: true), deadline.Token);

        List<byte[]> received = await peer.ReadToCloseAsync(deadline.Token);

        Assert.Equal(messages.Length, received.Count);
        Assert.InRange(peer.Stream.Reads, 1, 40);
    }

    [Fact]
    public async Task Dispose_WhenBytesAreLeftInTheReadAheadBuffer_ReturnsItOnce()
    {
        byte[][] messages = [.. Enumerable.Range(0, 20).Select(i => Payload(new Random(i), 64))];
        using SpyBufferPool pool = SpyBufferPool.Install();
        using Peer peer = new(int.MaxValue);
        using CancellationTokenSource deadline = new(s_timeout);
        await peer.Client.SendAsync(Wire(messages, thenClose: false), deadline.Token);
        byte[] buffer = new byte[1024];
        for (int i = 0; i < 3; i++)
        {
            _ = await peer.WebSocket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
        }

        int held = pool.Outstanding;
        await peer.Cork.DisposeAsync();
        await peer.Cork.DisposeAsync();

        Assert.Equal(1, held);
        _ = Assert.Single(pool.ReturnedBuffers);
        Assert.Equal(0, pool.Outstanding);
    }

    [Fact]
    public async Task ReadAsync_WhenTheSocketHasNothingMore_HoldsNoBuffer()
    {
        using SpyBufferPool pool = SpyBufferPool.Install();
        using Peer peer = new(int.MaxValue);
        using CancellationTokenSource deadline = new(s_timeout);
        byte[] buffer = new byte[4096];

        // Messages that fill the reads exactly, so "more is probably there" is wrong every time.
        foreach (int size in new[] { 119, 1000, 2000 })
        {
            await peer.Client.SendAsync(Wire([Payload(new Random(size), size)], thenClose: false), deadline.Token);
            for (int read = 0; read < size;)
            {
                read += (await peer.WebSocket.ReceiveAsync(buffer.AsMemory(), deadline.Token)).Count;
            }
        }

        ValueTask<ValueWebSocketReceiveResult> idle = peer.WebSocket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);

        Assert.False(idle.IsCompleted);
        Assert.Equal(0, pool.Outstanding);
        peer.WebSocket.Abort();
        _ = await Assert.ThrowsAnyAsync<Exception>(async () => await idle);
    }

    private static byte[] Payload(Random random, int size)
    {
        byte[] payload = new byte[size];
        random.NextBytes(payload);
        return payload;
    }

    /// <summary>Client frames with a zero mask key, so the payload goes on the wire as it is.</summary>
    private static byte[] Wire(IEnumerable<byte[]> messages, bool thenClose)
    {
        using MemoryStream wire = new();
        Span<byte> length = stackalloc byte[8];
        foreach (byte[] message in messages)
        {
            wire.WriteByte(0x82);
            if (message.Length < 126)
            {
                wire.WriteByte((byte)(0x80 | message.Length));
            }
            else if (message.Length <= ushort.MaxValue)
            {
                wire.WriteByte(0x80 | 126);
                BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)message.Length);
                wire.Write(length[..2]);
            }
            else
            {
                wire.WriteByte(0x80 | 127);
                BinaryPrimitives.WriteUInt64BigEndian(length, (ulong)message.Length);
                wire.Write(length);
            }

            wire.Write([0, 0, 0, 0]);
            wire.Write(message);
        }

        if (thenClose)
        {
            wire.Write([0x88, 0x82, 0, 0, 0, 0, 0x03, 0xE8]);
        }

        return wire.ToArray();
    }

    private static async Task SendInPiecesAsync(Socket socket, byte[] wire, Random random, CancellationToken cancellationToken)
    {
        for (int sent = 0; sent < wire.Length;)
        {
            int piece = Math.Min(random.Next(1, 20_000), wire.Length - sent);
            sent += await socket.SendAsync(wire.AsMemory(sent, piece), cancellationToken);
        }
    }

    /// <summary>A socket that hands over at most a random part of what each read asks for, and counts the reads.</summary>
    private sealed class PiecewiseStream(Socket socket, int maxDelivery) : NetworkStream(socket, ownsSocket: true)
    {
        private readonly Random _random = new(maxDelivery);

        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            this.Reads++;
            int most = maxDelivery == int.MaxValue ? buffer.Length : Math.Min(buffer.Length, _random.Next(1, maxDelivery + 1));
            return base.ReadAsync(buffer[..most], cancellationToken);
        }
    }

    private sealed class Peer : IDisposable
    {
        public Peer(int maxDelivery)
        {
            using Socket accept = WebSocketPair.Listen();
            this.Client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            this.Client.Connect(accept.LocalEndPoint!);
            this.Stream = new PiecewiseStream(accept.Accept(), maxDelivery);
            this.Cork = new CoalescingWriteStream(this.Stream);
            this.WebSocket = WebSocket.CreateFromStream(this.Cork, new WebSocketCreationOptions { IsServer = true });
        }

        public Socket Client { get; }

        public PiecewiseStream Stream { get; }

        public CoalescingWriteStream Cork { get; }

        public WebSocket WebSocket { get; }

        public async Task<List<byte[]>> ReadToCloseAsync(CancellationToken cancellationToken)
        {
            List<byte[]> messages = [];
            using MemoryStream message = new();
            byte[] buffer = new byte[32_000];
            while (true)
            {
                ValueWebSocketReceiveResult result = await this.WebSocket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return messages;
                }

                message.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                {
                    messages.Add(message.ToArray());
                    message.SetLength(0);
                }
            }
        }

        public void Dispose()
        {
            this.WebSocket.Dispose();
            this.Cork.Dispose();
            this.Client.Dispose();
        }
    }
}
