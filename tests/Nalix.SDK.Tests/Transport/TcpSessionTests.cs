// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Configuration;
using Nalix.Environment.Options;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Tests.TestSupport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

[Collection(TestCollections.RealServer)]
public sealed class TcpSessionTests : IDisposable
{
    public TcpSessionTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task SendAsync_WhenSequenceIdUnset_AutoStampsIncrementingValues()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
        try
        {
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await client.ConnectAsync();
            using Socket serverSide = await acceptTask;

            TimeSync first = new();
            Assert.Equal((ushort)0, first.Header.SequenceId);
            await client.SendAsync(first, CancellationToken.None);
            ushort firstSeq = await ReadSequenceIdAsync(serverSide);

            TimeSync second = new();
            await client.SendAsync(second, CancellationToken.None);
            ushort secondSeq = await ReadSequenceIdAsync(serverSide);

            Assert.NotEqual((ushort)0, firstSeq);
            Assert.Equal((ushort)(firstSeq + 1), secondSeq);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SendAsync_WhenTheCallerHasCancelled_ThrowsOperationCanceledException()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
        try
        {
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await client.ConnectAsync();
            using Socket serverSide = await acceptTask;

            using CancellationTokenSource cts = new();
            await cts.CancelAsync();

            // The caller's own cancellation is not a network failure: it surfaces as OperationCanceledException,
            // and the connection, which nothing was written to, stays up.
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(new TimeSync(), cts.Token));
            Assert.True(client.IsConnected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SendAsync_RawPayloadWhenTheCallerHasCancelled_ThrowsOperationCanceledException()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
        try
        {
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await client.ConnectAsync();
            using Socket serverSide = await acceptTask;

            using CancellationTokenSource cts = new();
            await cts.CancelAsync();

            // Like the packet overload: nothing was written, so the send must not complete as if it had been.
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(new byte[] { 1, 2, 3 }, encrypt: false, cts.Token));
            Assert.True(client.IsConnected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SendAsync_RawPayloadWhenNotConnected_ThrowsNetworkException()
    {
        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = 1, AutoReconnectEnabled = false });

        _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(() => client.SendAsync(new byte[] { 1, 2, 3 }, encrypt: false));
    }

    [Fact]
    public async Task SendAsync_WhenPayloadExceedsMaxPayloadSize_ThrowsAndKeepsTheConnection()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        using TcpSession client = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            CompressionEnabled = false,
            AutoReconnectEnabled = false,
        });
        int disconnects = 0;
        client.OnDisconnected += (_, _) => _ = Interlocked.Increment(ref disconnects);

        try
        {
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await client.ConnectAsync();
            using Socket serverSide = await acceptTask;

            int maxPayloadSize = ConfigurationManager.Instance.Get<FragmentOptions>().MaxPayloadSize;
            byte[] tooLarge = new byte[maxPayloadSize + 1];

            // An oversized payload is the caller's mistake: nothing reaches the wire, so the connection stays up.
            _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.SendAsync(tooLarge, encrypt: false));
            Assert.True(client.IsConnected);
            Assert.Equal(0, Volatile.Read(ref disconnects));

            TimeSync next = new();
            next.SequenceId = 4242;
            await client.SendAsync(next, CancellationToken.None);
            Assert.Equal((ushort)4242, await ReadSequenceIdAsync(serverSide));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SendAsync_WhenSequenceIdAlreadySet_DoesNotOverwrite()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
        try
        {
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await client.ConnectAsync();
            using Socket serverSide = await acceptTask;

            TimeSync request = new();
            request.Initialize(ControlType.PING, 7777, PacketFlags.NONE);

            await client.SendAsync(request, CancellationToken.None);
            ushort observedSeq = await ReadSequenceIdAsync(serverSide);

            Assert.Equal((ushort)7777, observedSeq);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ConnectAsync_WhenAlreadyConnected_DoesNotRaiseOnDisconnected()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });

            int connectedCount = 0;
            int disconnectedCount = 0;
            session.OnConnected += (_, _) => Interlocked.Increment(ref connectedCount);
            session.OnDisconnected += (_, _) => Interlocked.Increment(ref disconnectedCount);

            Task<Socket> accept1 = listener.AcceptSocketAsync();
            await session.ConnectAsync();
            using Socket s1 = await accept1;

            Task<Socket> accept2 = listener.AcceptSocketAsync();
            await session.ConnectAsync();
            using Socket s2 = await accept2;

            Assert.Equal(2, connectedCount);
            Assert.Equal(0, disconnectedCount);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task KeepAlive_WhenServerIsBlackholed_FaultsAndRaisesOnDisconnected()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        try
        {
            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                KeepAliveIntervalMillis = 100,
                KeepAliveTimeoutMillis = 100,
                KeepAliveMissThreshold = 2
            });

            TaskCompletionSource<Exception> disconnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnDisconnected += (_, ex) => disconnectedTcs.TrySetResult(ex);

            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await session.ConnectAsync();
            using Socket blackholeServer = await acceptTask;
            _ = blackholeServer; // Accepts TCP connection and reads/sends nothing (black-hole).

            Exception ex = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(ex);
            Assert.False(session.IsConnected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task OnDisconnected_WhenServerClosesOrKeepaliveFails_CarriesTheTransportCause()
    {
        // The WebSocket session keeps the transport's reason as the disconnect error's inner exception; the TCP
        // session must too, so OnDisconnected and in-flight requests can tell a reset from a keepalive failure.
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        try
        {
            using TcpSession closed = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
            TaskCompletionSource<Exception> closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closed.OnDisconnected += (_, ex) => closedTcs.TrySetResult(ex);

            Task<Socket> acceptTask = listener.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
            await closed.ConnectAsync(ct: TestContext.Current.CancellationToken);
            using (Socket serverSide = await acceptTask)
            {
                serverSide.Shutdown(SocketShutdown.Both);
            }

            Exception reset = await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            _ = Assert.IsType<Nalix.Abstractions.Exceptions.NetworkException>(reset);
            _ = Assert.IsType<SocketException>(reset.InnerException);

            using TcpSession blackholed = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                KeepAliveIntervalMillis = 100,
                KeepAliveTimeoutMillis = 100,
                KeepAliveMissThreshold = 1
            });
            TaskCompletionSource<Exception> blackholedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            blackholed.OnDisconnected += (_, ex) => blackholedTcs.TrySetResult(ex);

            acceptTask = listener.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
            await blackholed.ConnectAsync(ct: TestContext.Current.CancellationToken);
            using Socket silentServer = await acceptTask;

            Exception keepalive = await blackholedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Contains("Keepalive failed", keepalive.InnerException?.Message, StringComparison.Ordinal);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task SendAsync_WhileConnectIsInProgress_FailsWithoutTearingDownTheConnectingSocket()
    {
        using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = 1, AutoReconnectEnabled = false });

        // ConnectAsync publishes its socket before the connect completes; stand in for that moment.
        System.Reflection.FieldInfo socketField = typeof(TcpSession).GetField(
            "_socket", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Socket connecting = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socketField.SetValue(session, connecting);

        int disconnected = 0;
        int errors = 0;
        session.OnDisconnected += (_, _) => Interlocked.Increment(ref disconnected);
        session.OnError += (_, _) => Interlocked.Increment(ref errors);

        _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(
            () => session.SendAsync(new byte[] { 1, 2, 3, 4 }, encrypt: false, TestContext.Current.CancellationToken));

        // The connect in progress must survive: its socket stays in place, and no OnDisconnected is raised for a
        // connection that never opened.
        Assert.Same(connecting, socketField.GetValue(session));
        Assert.Equal(0, Volatile.Read(ref disconnected));
        Assert.Equal(0, Volatile.Read(ref errors));
    }

    [Fact]
    public async Task KeepAlive_WhenFaultedWithDispatcher_RaisesOnErrorThroughDispatcherAndDisconnects()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        try
        {
            AsyncCaptureDispatcher dispatcher = new();
            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                KeepAliveIntervalMillis = 100,
                KeepAliveTimeoutMillis = 100,
                KeepAliveMissThreshold = 1,
                Dispatcher = dispatcher
            });

            // A handler that only works on the dispatcher's thread (a UI handler, for example) throws when it is
            // called anywhere else; the keepalive fault must still tear the connection down.
            session.OnError += (_, _) => throw new InvalidOperationException("handler-error");

            TaskCompletionSource<Exception> disconnectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            session.OnDisconnected += (_, ex) => disconnectedTcs.TrySetResult(ex);

            Task<Socket> acceptTask = listener.AcceptSocketAsync(TestContext.Current.CancellationToken).AsTask();
            await session.ConnectAsync(ct: TestContext.Current.CancellationToken);
            using Socket blackholeServer = await acceptTask;

            Exception ex = await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.NotNull(ex);
            Assert.False(session.IsConnected);

            await dispatcher.DrainAsync();
            Assert.Contains(dispatcher.Errors, e => e.Message == "handler-error");
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<ushort> ReadSequenceIdAsync(Socket socket)
    {
        byte[] lengthBuf = new byte[2];
        await ReadExactAsync(socket, lengthBuf);
        ushort totalLen = BinaryPrimitives.ReadUInt16LittleEndian(lengthBuf);

        byte[] body = new byte[totalLen - 2];
        await ReadExactAsync(socket, body);

        // Common packet header layout: OpCode(2) Flags(1) Priority(1) SequenceId(2) ...
        return BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4, 2));
    }

    private static async Task ReadExactAsync(Socket socket, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None);
            Assert.True(n > 0, "Socket closed before the expected bytes arrived.");
            read += n;
        }
    }

    [Fact]
    public async Task Connect_OverIPv6LoopbackWithCustomDispatcher_MarshalsEventsAndRetainsLease()
    {
        if (!global::System.Net.Sockets.Socket.OSSupportsIPv6)
        {
            return;
        }

        using global::System.Net.Sockets.TcpListener listener = new global::System.Net.Sockets.TcpListener(global::System.Net.IPAddress.IPv6Loopback, 0);
        listener.Start();
        ushort port = (ushort)((global::System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        AsyncCaptureDispatcher dispatcher = new();
        TransportOptions opts = new()
        {
            Address = "::1",
            Port = port,
            AutoReconnectEnabled = false,
            Dispatcher = dispatcher
        };

        using TcpSession client = new(opts);
        TaskCompletionSource<bool> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<byte[]> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnConnected += (_, _) => _ = connected.TrySetResult(true);
        client.OnMessageReceived += (_, lease) => _ = received.TrySetResult(lease.Span.ToArray());
        client.OnDisconnected += (_, _) => _ = disconnected.TrySetResult(true);

        global::System.Collections.Concurrent.ConcurrentQueue<Exception> errors = new();
        TaskCompletionSource<bool> asyncErrorReported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnError += (_, ex) =>
        {
            errors.Enqueue(ex);
            if (ex.Message == "async-tcp-handler-error")
            {
                _ = asyncErrorReported.TrySetResult(true);
            }
        };
        int asyncIdx = 0;
        client.OnMessageAsync += _ =>
        {
            int idx = Interlocked.Increment(ref asyncIdx);
            if (idx == 1)
            {
                return Task.CompletedTask;
            }
            if (idx == 2)
            {
                throw new InvalidOperationException("sync-tcp-handler-error");
            }
            return Task.Run(async () =>
            {
                await Task.Delay(10);
                throw new InvalidOperationException("async-tcp-handler-error");
            });
        };

        Task<global::System.Net.Sockets.Socket> acceptTask = listener.AcceptSocketAsync();
        await client.ConnectAsync(ct: TestContext.Current.CancellationToken);
        using global::System.Net.Sockets.Socket serverSocket = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(global::System.Net.Sockets.AddressFamily.InterNetworkV6, serverSocket.AddressFamily);
        Assert.True(await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        byte[] payload = new byte[32];
        for (int i = 12; i < payload.Length; i++)
        {
            payload[i] = (byte)(i + 1);
        }

        byte[] wireFrame = new byte[TcpSession.HeaderSize + payload.Length];
        global::System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(wireFrame, (ushort)wireFrame.Length);
        payload.CopyTo(wireFrame, TcpSession.HeaderSize);

        _ = await serverSocket.SendAsync(wireFrame, global::System.Net.Sockets.SocketFlags.None, TestContext.Current.CancellationToken);
        byte[] delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(payload, delivered);

        // Send two more frames to cover OnMessageAsync synchronous throw and async continuation fault paths.
        _ = await serverSocket.SendAsync(wireFrame, global::System.Net.Sockets.SocketFlags.None, TestContext.Current.CancellationToken);
        _ = await serverSocket.SendAsync(wireFrame, global::System.Net.Sockets.SocketFlags.None, TestContext.Current.CancellationToken);

        serverSocket.Shutdown(global::System.Net.Sockets.SocketShutdown.Both);
        serverSocket.Dispose();

        Assert.True(await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(await asyncErrorReported.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await dispatcher.DrainAsync();
        Assert.True(dispatcher.PostCount >= 3);
        Assert.Empty(dispatcher.Errors);
        Assert.Contains(errors, e => e.Message == "sync-tcp-handler-error");
        Assert.Contains(errors, e => e.Message == "async-tcp-handler-error");
    }

    [Fact]
    public async Task Connect_WithHostnameAndFailure_UsesDualModeAndDispatchesOnError()
    {
        using global::System.Net.Sockets.TcpListener listener = new global::System.Net.Sockets.TcpListener(global::System.Net.IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((global::System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        using TcpSession session = new(new TransportOptions
        {
            Address = "localhost",
            Port = port,
            AutoReconnectEnabled = false
        });

        Task<global::System.Net.Sockets.Socket> acceptTask = listener.AcceptSocketAsync();
        await session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        using global::System.Net.Sockets.Socket accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(session.IsConnected);
        await session.DisconnectAsync();
        listener.Stop();

        using TcpSession failed = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = port,
            AutoReconnectEnabled = false,
            ConnectTimeoutMillis = 1500
        });
        TaskCompletionSource<Exception> errorTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        failed.OnError += (_, ex) => _ = errorTcs.TrySetResult(ex);
        _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(
            () => failed.ConnectAsync(ct: TestContext.Current.CancellationToken));
        _ = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ConnectAsync_WhenFirstCallerCancelsCoalescedWait_SecondCallerStillConnects()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        using TcpSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            AutoReconnectEnabled = false,
            ConnectTimeoutMillis = 5000
        });

        try
        {
            // Hold _connectionLock briefly so Caller A and Caller B coalesce onto the same _connectingTask.
            SemaphoreSlim connLock = (SemaphoreSlim)typeof(TcpSession).GetField(
                "_connectionLock",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session)!;
            await connLock.WaitAsync(TestContext.Current.CancellationToken);

            using CancellationTokenSource ctsA = new();
            Task callerA = session.ConnectAsync("127.0.0.1", (ushort)port, ctsA.Token);
            Task callerB = session.ConnectAsync("127.0.0.1", (ushort)port, TestContext.Current.CancellationToken);

            // Caller A gives up while Caller B still wants the shared connection.
            await ctsA.CancelAsync();
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerA);

            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            _ = connLock.Release();

            await callerB.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            using Socket serverSide = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(session.IsConnected);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ConnectWithProxy_WithEndpoint_SendsProxyProtocolV2HeaderFirst()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        byte[] proxyHeader = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A, 0x20, 0x00, 0x00, 0x00];
        using TcpSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            AutoReconnectEnabled = false
        });

        try
        {
            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await session.ConnectWithProxyAsync(proxyHeader, "127.0.0.1", (ushort)port, TestContext.Current.CancellationToken);
            using Socket serverSide = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            byte[] received = new byte[proxyHeader.Length];
            await ReadExactAsync(serverSide, received);

            Assert.Equal(proxyHeader, received);
            Assert.True(session.IsConnected);
            await session.DisconnectAsync();
        }
        finally
        {
            listener.Stop();
        }
    }

    private sealed class AsyncCaptureDispatcher : Nalix.SDK.IThreadDispatcher
    {
        private int _postCount;
        private readonly global::System.Collections.Concurrent.ConcurrentQueue<Task> _tasks = new();
        public global::System.Collections.Concurrent.ConcurrentQueue<Exception> Errors { get; } = new();
        public int PostCount => Volatile.Read(ref _postCount);

        public void Post(Action action)
        {
            _ = Interlocked.Increment(ref _postCount);
            _tasks.Enqueue(Task.Run(async () =>
            {
                await Task.Delay(25).ConfigureAwait(false);
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    this.Errors.Enqueue(ex);
                }
            }));
        }

        public Task DrainAsync() => Task.WhenAll([.. _tasks]);
    }

    // Subscribes to every SDK diagnostic while these tests run, so the diagnostics on the reconnect, resume,
    // handshake and request paths they take are built and written (and cannot throw) instead of skipped.
    private readonly DiagnosticCapture _diagnostics = new(string.Empty);

    public void Dispose()
    {
        _diagnostics.Dispose();
        Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);
    }
}
