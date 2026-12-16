// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Environment.Memory;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class DatagramSessionDispatchTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);
    private static readonly MethodInfo s_dispatch = typeof(DatagramSession).GetMethod("DispatchDeliveries", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Fact]
    public async Task DispatchDeliveries_FromTwoThreads_KeepsDeliveryOrder()
    {
        // The receive loop and the timer both dispatch; a second thread must not overtake a slow handler.
        using DatagramSession session = new(new FakeStreamSession());
        ConcurrentQueue<int> handled = new();
        using ManualResetEventSlim firstEntered = new();
        using ManualResetEventSlim releaseFirst = new();

        session.OnMessageReceived += (_, lease) =>
        {
            if (lease.Length == 20)
            {
                firstEntered.Set();
                _ = releaseFirst.Wait(s_timeout);
            }

            handled.Enqueue(lease.Length);
        };

        Deliver(session, 20);
        Task first = Task.Run(() => s_dispatch.Invoke(session, null));
        Assert.True(firstEntered.Wait(s_timeout));

        // Message 2 arrives while message 1's handler is still running.
        Deliver(session, 21);
        Task second = Task.Run(() => s_dispatch.Invoke(session, null));
        await Task.Delay(100);
        releaseFirst.Set();

        await Task.WhenAll(first, second).WaitAsync(s_timeout);

        Assert.Equal([20, 21], handled);
    }

    [Fact]
    public async Task ConnectAsync_OverLiveSession_FailsInFlightRequestWithoutRaisingOnDisconnected()
    {
        // ConnectAsync tears the current engine down without raising OnDisconnected; a request still waiting on
        // that engine can never be answered and must fail now, as on a TCP or WebSocket session, not time out.
        using Nalix.SDK.Tests.TestSupport.FakeSession stream = new(false);
        using DatagramSession session = new(stream);
        int disconnects = 0;
        session.OnDisconnected += (_, _) => Interlocked.Increment(ref disconnects);

#pragma warning disable CA2000 // Teardown disposes the socket it takes over.
        System.Net.Sockets.Socket live = new(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
#pragma warning restore CA2000
        typeof(DatagramSession).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, live);

        ValueTask<Nalix.Codec.ProtocolFrames.Control> pending = Nalix.SDK.Transport.Internal.PacketAwaiter.AwaitAsync<Nalix.Codec.ProtocolFrames.Control>(
            session,
            static _ => true,
            timeoutMs: 0,
            sendAsync: static _ => Task.CompletedTask,
            TestContext.Current.CancellationToken);

        // The stream is not connected, so the ticket request fails after the old engine was torn down.
        _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(
            () => session.ConnectAsync(ct: TestContext.Current.CancellationToken));

        _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(
            () => pending.AsTask().WaitAsync(s_timeout, TestContext.Current.CancellationToken));
        Assert.Equal(0, Volatile.Read(ref disconnects));
    }

    [Fact]
    public void SupportsAutoReconnect_OnDatagramSession_ReturnsFalse()
    {
        using Nalix.SDK.Tests.TestSupport.FakeSession stream = new Nalix.SDK.Tests.TestSupport.FakeSession(true);
        using DatagramSession session = new DatagramSession(stream);

        System.Reflection.PropertyInfo? prop = typeof(TransportSession).GetProperty(
            "SupportsAutoReconnect",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(prop);
        Assert.False((bool)prop!.GetValue(session)!);
    }

    [Fact]
    public async Task ReceiveLoop_UnexpectedSocketException_RaisesOnErrorAndExits()
    {
        using Nalix.SDK.Tests.TestSupport.FakeSession stream = new Nalix.SDK.Tests.TestSupport.FakeSession(false);
        using DatagramSession session = new DatagramSession(stream);

        TaskCompletionSource<Exception> errorTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnError += (_, ex) => _ = errorTcs.TrySetResult(ex);

        System.Reflection.MethodInfo? receiveLoop = typeof(DatagramSession).GetMethod(
            "ReceiveLoop",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(receiveLoop);

        using System.Net.Sockets.Socket socket = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Dgram,
            System.Net.Sockets.ProtocolType.Udp);
        socket.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        socket.ReceiveTimeout = 50;

        // A short ReceiveTimeout on a quiet bound UDP socket causes Receive() to raise SocketException(TimedOut)
        // on both Windows and Linux, exercising the unexpected SocketException handler (OnError + Teardown) deterministically.
        Task loopTask = Task.Run(() => receiveLoop!.Invoke(session, [socket, CancellationToken.None]), TestContext.Current.CancellationToken);

        await loopTask.WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        Exception captured = await errorTcs.Task.WaitAsync(s_timeout, TestContext.Current.CancellationToken);
        _ = Assert.IsType<System.Net.Sockets.SocketException>(captured);
    }

    [Fact]
    public async Task SendAsync_RawPayloadWithCanceledToken_ThrowsOperationCanceledException()
    {
        // Like the packet overloads, the raw payload overload observes its token before it touches the engine.
        using Nalix.SDK.Tests.TestSupport.FakeSession stream = new(false);
        using DatagramSession session = new(stream);
        using CancellationTokenSource cts = new();
        await cts.CancelAsync();

        _ = await Assert.ThrowsAsync<OperationCanceledException>(
            () => session.SendAsync(new byte[] { 1, 2, 3 }, encrypt: null, cts.Token));
    }

    [Fact]
    public async Task DisposeAsync_CalledViaAwaitUsing_CompletesCleanly()
    {
        using Nalix.SDK.Tests.TestSupport.FakeSession stream = new Nalix.SDK.Tests.TestSupport.FakeSession(true);
        await using DatagramSession session = new DatagramSession(stream);
        Assert.False(session.IsConnected);
    }

    /// <summary>Queues a plain frame of <paramref name="length"/> bytes as if the engine had delivered it.</summary>
    private static void Deliver(DatagramSession session, int length)
    {
        Lock engineLock = (Lock)typeof(DatagramSession).GetField("_engineLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        List<(BufferLease Message, DeliveryMethod Method, byte Channel)> deliveries = (List<(BufferLease Message, DeliveryMethod Method, byte Channel)>)typeof(DatagramSession)
            .GetField("_deliveries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;

        lock (engineLock)
        {
            deliveries.Add((BufferLease.CopyFrom(new byte[length]), DeliveryMethod.ReliableOrdered, 0));
        }
    }
}
