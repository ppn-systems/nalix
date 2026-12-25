// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Integration.Tests.TestSupport;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.Integration.Tests.Tcp;

/// <summary>
/// Every receive loop of a <see cref="TcpSession"/> reassembles fragments on its own: neither disposal nor a newer loop
/// works with the assembler of a loop that is still running.
/// </summary>
[Collection(TestCollections.BufferPool)]
public sealed class TcpSessionReceiveStateReleaseTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    private readonly PoisonBufferPool _pool = PoisonBufferPool.Install();

    public TcpSessionReceiveStateReleaseTests()
    {
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _listener.Listen(16);
    }

    public void Dispose()
    {
        _listener.Dispose();
        _pool.Dispose();
    }

    [Fact]
    public async Task Dispose_WhileFragmentsArrive_ReturnsEverythingOnceAndWritesNothingAfter()
    {
        // Two streams of small chunks, over and over: the loop is in the assembler nearly all the time.
        List<byte> traffic = [];
        for (int chunk = 0; chunk < 40; chunk++)
        {
            traffic.AddRange(FrameBytes.Chunk(1, chunk, 40, FrameBytes.Payload(200)));
            traffic.AddRange(FrameBytes.Chunk(2, chunk, 40, FrameBytes.Payload(200)));
        }

        byte[] bytes = [.. traffic];
        int disposeFailures = 0;

        for (int i = 0; i < 300; i++)
        {
            TcpSession session = this.CreateSession();
            TaskCompletionSource receiving = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnMessageReceived += (_, _) => receiving.TrySetResult();
            (Socket server, Task sending) = await this.ConnectAsync(session, bytes);
            Task loop = LoopOf(session);
            await receiving.Task.WaitAsync(s_timeout);

            try
            {
                await Task.Run(session.Dispose);
            }
            catch (InvalidOperationException)
            {
                // Disposal met the loop inside the assembler.
                disposeFailures++;
            }

            await loop.WaitAsync(s_timeout);
            server.Dispose();
            await sending.WaitAsync(s_timeout);
        }

        await this.AssertAllReturnedAsync(disposeFailures);
    }

    [Fact]
    public async Task ConnectAsync_WhileTheOldLoopIsHeldInAHandler_ReassemblesOnTheNewLoopAlone()
    {
        TcpSession session = this.CreateSession();
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();
        ConcurrentQueue<byte[]> messages = new();
        ConcurrentQueue<Exception> errors = new();
        SemaphoreSlim delivered = new(0);
        session.OnError += (_, ex) => errors.Enqueue(ex);
        session.OnMessageReceived += (_, lease) =>
        {
            messages.Enqueue(lease.Span.ToArray());
            _ = delivered.Release();
            if (!entered.IsSet)
            {
                entered.Set();
                _ = release.Wait(s_timeout);
            }
        };

        byte[] head = FrameBytes.Payload(100, 0x22);
        byte[] tail = new byte[100];
        tail.AsSpan().Fill(0x33);

        // The old connection is lost in the middle of a stream, while its loop is in the handler.
        (Socket first, Task _) = await this.ConnectAsync(
            session, [.. FrameBytes.Chunk(7, 0, 2, head), .. FrameBytes.Frame(FrameBytes.Payload(8))], repeat: false);
        Task oldLoop = LoopOf(session);
        Assert.True(await delivered.WaitAsync(s_timeout));
        await session.DisconnectAsync();
        first.Dispose();

        (Socket second, Task _) = await this.ConnectAsync(
            session, [.. FrameBytes.Chunk(7, 0, 2, head), .. FrameBytes.Frame(FrameBytes.Payload(16))], repeat: false);
        Assert.True(await delivered.WaitAsync(s_timeout), $"errors: {string.Join("; ", errors)}");
        release.Set();
        await oldLoop.WaitAsync(s_timeout);
        _ = await second.SendAsync(FrameBytes.Chunk(7, 1, 2, tail), SocketFlags.None);

        Assert.True(await delivered.WaitAsync(s_timeout), $"errors: {string.Join("; ", errors)}");
        Assert.Equal((byte[])[.. head, .. tail], messages.ToArray()[^1]);
        Assert.Empty(errors);

        Task loop = LoopOf(session);
        session.Dispose();
        await loop.WaitAsync(s_timeout);
        second.Dispose();
        await this.AssertAllReturnedAsync();
    }

    private TcpSession CreateSession() => new(new TransportOptions
    {
        Address = "127.0.0.1",
        Port = (ushort)((IPEndPoint)_listener.LocalEndPoint!).Port
    });

    /// <summary>Connects the session and lets the raw peer send <paramref name="bytes"/>, over and over if asked.</summary>
    private async Task<(Socket Server, Task Sending)> ConnectAsync(TcpSession session, byte[] bytes, bool repeat = true)
    {
        Task<Socket> accept = _listener.AcceptAsync();
        await session.ConnectAsync().WaitAsync(s_timeout);
        Socket server = await accept.WaitAsync(s_timeout);

        Task sending = Task.Run(async () =>
        {
            try
            {
                do
                {
                    _ = await server.SendAsync(bytes, SocketFlags.None);
                }
                while (repeat);
            }
            catch (SocketException)
            {
                // The session closed the connection.
            }
            catch (ObjectDisposedException)
            {
                // The test closed the peer.
            }
        });

        return (server, sending);
    }

    private async Task AssertAllReturnedAsync(int disposeFailures = 0)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(10) && _pool.Outstanding != 0)
        {
            await Task.Delay(10);
        }

        // Disposals that threw; arrays written after their return, returned twice, not returned.
        Assert.Equal((0, 0, 0, 0), (disposeFailures, _pool.WrittenAfterReturn, _pool.ReturnedTwice, _pool.Outstanding));
    }

    private static Task LoopOf(TcpSession session)
        => (Task)typeof(TcpSession).GetField("_loopTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
}
