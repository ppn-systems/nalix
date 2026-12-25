// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

/// <summary>
/// A send that ended may still be in the output of the session, behind a write in progress: disconnecting must not
/// lose it, and a broken connection must not carry it over to the next one.
/// </summary>
public sealed class TcpSessionOutputTests
{
    public enum Close
    {
        Disconnect,
        DisposeAsync,
        Dispose
    }

    [Theory]
    [InlineData(Close.Disconnect)]
    [InlineData(Close.DisposeAsync)]
    public async Task DisconnectAsync_AfterAwaitedSendsFromSeveralCallers_DeliversEveryOne(Close close)
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();

        for (int round = 0; round < 1000; round++)
        {
            (TcpSession session, Socket server) = await ConnectAsync(peer, deadline.Token);
            Task<List<int>> received = ReadToEndAsync(server, deadline.Token);

            await Task.WhenAll(Enumerable.Range(0, 4).Select(caller => Task.Run(async () =>
            {
                for (int i = 0; i < 4; i++)
                {
                    await session.SendAsync(Frame((caller * 4) + i, 64), encrypt: false, deadline.Token);
                }
            }, deadline.Token)));
            await CloseAsync(session, close);

            Assert.Equal(Enumerable.Range(0, 16), (await received).Order());
            session.Dispose();
            server.Dispose();
        }
    }

    [Theory]
    [InlineData(Close.Disconnect)]
    [InlineData(Close.DisposeAsync)]
    [InlineData(Close.Dispose)]
    public async Task DisconnectAsync_WhenFramesAreHeld_WritesThemBeforeClosing(Close close)
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        (TcpSession session, Socket server) = await ConnectAsync(peer, deadline.Token);
        using (session)
        {
            (List<int> sent, List<int> received, List<Task> sends) = await FillAsync(session, server, deadline.Token);

            // Dispose() blocks its caller while it drains, so it runs beside the reading peer.
            Task closing = Task.Run(() => CloseAsync(session, close), deadline.Token);
            received.AddRange(await ReadToEndAsync(server, deadline.Token));
            await closing.WaitAsync(deadline.Token);
            await Task.WhenAll(sends).WaitAsync(deadline.Token);

            Assert.Equal(sent, received);
        }
    }

    [Theory]
    [InlineData(Close.Disconnect)]
    [InlineData(Close.DisposeAsync)]
    [InlineData(Close.Dispose)]
    public async Task DisconnectAsync_WhenPeerDoesNotRead_EndsWithinItsBound(Close close)
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        (TcpSession session, Socket server) = await ConnectAsync(peer, deadline.Token);
        using (session)
        {
            (_, _, List<Task> sends) = await FillAsync(session, server, deadline.Token);

            await Task.Run(() => CloseAsync(session, close), deadline.Token).WaitAsync(TimeSpan.FromSeconds(10), deadline.Token);

            Assert.False(session.IsConnected);
            // Windows may end a write that waits in the kernel without an error although the connection is gone.
            Exception? failure = await Record.ExceptionAsync(() => Task.WhenAll(sends).WaitAsync(deadline.Token));
            if (failure is not null || !OperatingSystem.IsWindows())
            {
                _ = Assert.IsType<NetworkException>(failure);
            }
        }
    }

    [Fact]
    public async Task SendAsync_WhileDisconnectDrains_IsNotAcceptedBehindTheWrite()
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        (TcpSession session, Socket server) = await ConnectAsync(peer, deadline.Token);
        using (session)
        {
            (List<int> sent, List<int> received, List<Task> sends) = await FillAsync(session, server, deadline.Token);

            Task disconnect = session.DisconnectAsync();
            Task late = session.SendAsync(Frame(-7, 64), encrypt: false, deadline.Token);
            bool acceptedAtOnce = late.IsCompletedSuccessfully;
            received.AddRange(await ReadToEndAsync(server, deadline.Token));
            await disconnect.WaitAsync(deadline.Token);
            await Task.WhenAll(sends).WaitAsync(deadline.Token);
            await late.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            Assert.False(acceptedAtOnce);

            // A send that failed promises nothing: the socket may be closed under a write whose bytes are on their way.
            bool arrived = received.Count > sent.Count;
            Assert.Equal(arrived ? [.. sent, -7] : sent, received);
            Assert.True(arrived || !late.IsCompletedSuccessfully);
        }
    }

    [Fact]
    public async Task SendAsync_WhenConnectionBreaksWithFramesHeld_FailsOnceAndTheNextConnectionSeesNoneOfThem()
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        (TcpSession session, Socket server) = await ConnectAsync(peer, deadline.Token);
        using (session)
        {
            int errors = 0;
            int disconnects = 0;
            TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnError += (_, _) => Interlocked.Increment(ref errors);
            session.OnDisconnected += (_, _) =>
            {
                _ = Interlocked.Increment(ref disconnects);
                _ = disconnected.TrySetResult();
            };

            using Control ping = new();
            ping.Initialize(ControlType.PING);
            Task<Control> request = session.RequestAsync<Control>(ping, RequestOptions.Default.WithTimeout(30_000), ct: deadline.Token).AsTask();
            Assert.NotNull(await FramePeer.ReadFrameAsync(server, deadline.Token));
            (_, _, List<Task> sends) = await FillAsync(session, server, deadline.Token);

            server.LingerState = new LingerOption(true, 0);
            server.Close();
            await disconnected.Task.WaitAsync(deadline.Token);
            _ = await Assert.ThrowsAnyAsync<NetworkException>(() => request.WaitAsync(deadline.Token));
            await Task.WhenAll(sends).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            Task<Socket> accept = peer.AcceptAsync(deadline.Token);
            await session.ConnectAsync("127.0.0.1", peer.Port, deadline.Token);
            using Socket next = await accept;
            (List<int> sent, List<int> received, List<Task> sendsAgain) = await FillAsync(session, next, deadline.Token, first: 1000);
            Task closing = session.DisconnectAsync();
            received.AddRange(await ReadToEndAsync(next, deadline.Token));
            await closing.WaitAsync(deadline.Token);
            await Task.WhenAll(sendsAgain).WaitAsync(deadline.Token);

            Assert.Equal(sent, received);
            Assert.Equal(1, errors);
            Assert.Equal(2, disconnects);
        }
    }

    [Fact]
    public async Task OnError_WhenHandlerThrows_StillDisconnectsOnce()
    {
        using CancellationTokenSource deadline = Deadline();
        using FramePeer peer = new();
        (TcpSession session, Socket server) = await ConnectAsync(peer, deadline.Token);
        using (session)
        {
            int disconnects = 0;
            TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnError += static (_, _) => throw new InvalidOperationException("A handler that fails.");
            session.OnDisconnected += (_, _) =>
            {
                _ = Interlocked.Increment(ref disconnects);
                _ = disconnected.TrySetResult();
            };
            using Control ping = new();
            ping.Initialize(ControlType.PING);
            Task<Control> request = session.RequestAsync<Control>(ping, RequestOptions.Default.WithTimeout(30_000), ct: deadline.Token).AsTask();
            Assert.NotNull(await FramePeer.ReadFrameAsync(server, deadline.Token));

            server.LingerState = new LingerOption(true, 0);
            server.Close();

            await disconnected.Task.WaitAsync(deadline.Token);
            _ = await Assert.ThrowsAnyAsync<NetworkException>(() => request.WaitAsync(deadline.Token));
            Assert.Equal(1, disconnects);
        }
    }

    private static CancellationTokenSource Deadline()
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(90));
        return source;
    }

    private static async Task<(TcpSession Session, Socket Server)> ConnectAsync(FramePeer peer, CancellationToken ct)
    {
        TcpSession session = new(new TransportOptions { CompressionEnabled = false, BufferSize = FramePeer.BufferSize });
        Task<Socket> accept = peer.AcceptAsync(ct);
        await session.ConnectAsync("127.0.0.1", peer.Port, ct);
        return (session, await accept);
    }

    private static async Task CloseAsync(TcpSession session, Close close)
    {
        switch (close)
        {
            case Close.Disconnect:
                await session.DisconnectAsync();
                break;
            case Close.DisposeAsync:
                await session.DisposeAsync();
                break;
            default:
                session.Dispose();
                break;
        }
    }

    /// <summary>
    /// Sends to a peer that does not read until a write stays stuck with 8 frames behind it. Returns every frame sent,
    /// in order, those the peer read on the way there, and the sends.
    /// </summary>
    private static async Task<(List<int> Sent, List<int> Read, List<Task> Sends)> FillAsync(
        TcpSession session, Socket server, CancellationToken ct, int first = 0)
    {
        List<int> sent = [];
        List<int> read = [];
        (List<Task> sends, _) = await StuckSend.FillAsync(
            () =>
            {
                sent.Add(first + sent.Count);
                return session.SendAsync(Frame(sent[^1], 4000), encrypt: false, ct);
            },
            static accepted => accepted >= 8,
            async made =>
            {
                while (read.Count < sent.Count)
                {
                    byte[]? frame = await FramePeer.ReadFrameAsync(server, ct);
                    Assert.NotNull(frame);
                    read.Add(Number(frame));
                }

                await Task.WhenAll(made).WaitAsync(ct);
            },
            ct);
        return (sent, read, sends);
    }

    private static byte[] Frame(int number, int size)
    {
        byte[] payload = new byte[size];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(size - 4), number);
        return payload;
    }

    private static int Number(byte[] frame) => BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(frame.Length - 4));

    private static async Task<List<int>> ReadToEndAsync(Socket socket, CancellationToken ct)
    {
        List<int> numbers = [];
        while (await FramePeer.ReadFrameAsync(socket, ct).ConfigureAwait(false) is { } frame)
        {
            numbers.Add(Number(frame));
        }

        return numbers;
    }
}
