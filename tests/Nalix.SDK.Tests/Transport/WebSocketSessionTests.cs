// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

public sealed class WebSocketSessionTests
{
    [Fact]
    public async Task ConnectReceiveSendAndOnMessageAsync_WithDispatcher_CoversLifecycleAndErrors()
    {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();
            await CompleteHandshakeAsync(stream);

            byte[] frame1 = BuildUnmaskedPayload(12);
            byte[] frame2 = BuildUnmaskedPayload(13);
            byte[] frame3 = BuildUnmaskedPayload(14);
            await SendServerFrameAsync(stream, opcode: 0x02, frame1);
            await SendServerFrameAsync(stream, opcode: 0x02, frame2);
            await SendServerFrameAsync(stream, opcode: 0x02, frame3);

            // Drain one masked client frame sent via SendAsync
            byte[] drain = new byte[256];
            _ = await stream.ReadAsync(drain);

            await SendServerFrameAsync(stream, opcode: 0x08, new byte[] { 0x03, 0xE8 });
        }, TestContext.Current.CancellationToken);

        TestDispatcher dispatcher = new();
        await using WebSocketSession session = new WebSocketSession(
            new TransportOptions
            {
                Address = "127.0.0.1",
                Port = port,
                AutoReconnectEnabled = false,
                Dispatcher = dispatcher
            },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        TaskCompletionSource<bool> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> asyncErrorReported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<byte> markers = new();
        ConcurrentQueue<Exception> errors = new();
        int asyncCallIndex = 0;

        session.OnConnected += (_, _) => _ = connected.TrySetResult(true);
        session.OnDisconnected += (_, _) => _ = disconnected.TrySetResult(true);
        session.OnError += (_, ex) =>
        {
            errors.Enqueue(ex);
            if (ex.Message == "async-ws-handler-error")
            {
                _ = asyncErrorReported.TrySetResult(true);
            }
        };
        session.OnMessageReceived += (_, lease) => markers.Enqueue(lease.Span[11]);
        session.OnMessageAsync += memory =>
        {
            int idx = Interlocked.Increment(ref asyncCallIndex);
            if (idx == 1)
            {
                return Task.CompletedTask;
            }
            if (idx == 2)
            {
                throw new InvalidOperationException("sync-ws-handler-error");
            }
            return Task.Run(async () =>
            {
                await Task.Delay(10);
                throw new InvalidOperationException("async-ws-handler-error");
            });
        };

        await session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        Assert.True(await connected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        await session.SendAsync(BuildUnmaskedPayload(99), ct: TestContext.Current.CancellationToken);

        Assert.True(await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(await asyncErrorReported.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await dispatcher.DrainAsync();
        Assert.Equal([12, 13, 14], [.. markers]);
        Assert.Contains(errors, e => e.Message == "sync-ws-handler-error");
        Assert.Contains(errors, e => e.Message == "async-ws-handler-error");
        Assert.True(dispatcher.PostCount >= 4);
    }

    [Fact]
    public async Task ConnectAsync_ToClosedPort_DispatchesOnErrorAndThrowsNetworkException()
    {
        using TcpListener probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        ushort unusedPort = (ushort)((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        await using WebSocketSession session = new WebSocketSession(
            new TransportOptions
            {
                Address = "127.0.0.1",
                Port = unusedPort,
                AutoReconnectEnabled = false,
                ConnectTimeoutMillis = 1500
            },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        TaskCompletionSource<Exception> errorTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnError += (_, ex) => _ = errorTcs.TrySetResult(ex);

        _ = await Assert.ThrowsAsync<NetworkException>(async () =>
            await session.ConnectAsync(ct: TestContext.Current.CancellationToken));

        Exception reported = await errorTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.NotNull(reported);
    }

    [Fact]
    public async Task Dispose_WhenConnectWaitsBehindPendingConnect_FailsTheWaitingConnect()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;

        // Accepts TCP but never answers the upgrade, so the first connect holds the connection lock until it times out.
        using TcpListener silent = new(IPAddress.Loopback, 0);
        silent.Start();
        ushort silentPort = (ushort)((IPEndPoint)silent.LocalEndpoint).Port;

        WebSocketSession session = new(
            new TransportOptions
            {
                Address = "127.0.0.1",
                Port = silentPort,
                AutoReconnectEnabled = false,
                ConnectTimeoutMillis = 1000
            },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        Task first = session.ConnectAsync(ct: testCt);

        // Another endpoint, so the second call queues on the lock instead of joining the first attempt.
        Task second = session.ConnectAsync(port: (ushort)(silentPort == ushort.MaxValue ? 1 : silentPort + 1), ct: testCt);
        Assert.False(second.IsCompleted);

        session.Dispose();

        _ = await Assert.ThrowsAnyAsync<Exception>(() => first.WaitAsync(TimeSpan.FromSeconds(10), testCt));
        _ = await Assert.ThrowsAsync<ObjectDisposedException>(() => second.WaitAsync(TimeSpan.FromSeconds(10), testCt));
    }

    [Fact]
    public async Task SendAsync_WhenTheCallerHasCancelled_ThrowsOperationCanceledException()
    {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();
            await CompleteHandshakeAsync(stream);
            await release.Task;
        }, TestContext.Current.CancellationToken);

        await using WebSocketSession session = new WebSocketSession(
            new TransportOptions { Address = "127.0.0.1", Port = port, AutoReconnectEnabled = false },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        try
        {
            await session.ConnectAsync(ct: TestContext.Current.CancellationToken);

            using CancellationTokenSource cts = new();
            await cts.CancelAsync();

            // The caller's own cancellation is not a network failure: it surfaces as OperationCanceledException.
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => session.SendAsync(new Nalix.Codec.ProtocolFrames.Control(), cts.Token));
            Assert.True(session.IsConnected);
        }
        finally
        {
            release.TrySetResult();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task SendAsync_RawPayloadWhenTheCallerHasCancelled_ThrowsOperationCanceledException()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();
            await CompleteHandshakeAsync(stream);
            await release.Task;
        }, TestContext.Current.CancellationToken);

        await using var session = new WebSocketSession(
            new TransportOptions { Address = "127.0.0.1", Port = port, AutoReconnectEnabled = false },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        try
        {
            await session.ConnectAsync(ct: TestContext.Current.CancellationToken);

            using CancellationTokenSource cts = new();
            await cts.CancelAsync();

            // Like the packet overload: nothing was written, so the send must not complete as if it had been.
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => session.SendAsync(new byte[] { 1, 2, 3 }, encrypt: false, cts.Token));
            Assert.True(session.IsConnected);
        }
        finally
        {
            release.TrySetResult();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task SendAsync_RawPayloadWhenNotConnected_ThrowsNetworkException()
    {
        await using var session = new WebSocketSession(
            new TransportOptions { Address = "127.0.0.1", Port = 1, AutoReconnectEnabled = false },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        _ = await Assert.ThrowsAsync<NetworkException>(
            () => session.SendAsync(new byte[] { 1, 2, 3 }, encrypt: false, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SendAsync_WhenNotConnected_DoesNotRaiseOnError()
    {
        await using var session = new WebSocketSession(
            new TransportOptions { Address = "127.0.0.1", Port = 1, AutoReconnectEnabled = false },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        Exception? reported = null;
        session.OnError += (_, ex) => reported = ex;

        // No socket yet: the send is simply "not delivered". It is not a transport fault, so it must not raise
        // OnError or run the fault teardown (which could close a socket a concurrent connect has just opened).
        _ = await Assert.ThrowsAsync<NetworkException>(
            () => session.SendAsync(new byte[] { 1, 2, 3 }, encrypt: false, TestContext.Current.CancellationToken));
        Assert.Null(reported);
    }

    [Fact]
    public async Task Send_WhenConnected_WritesABinaryFrame()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        TaskCompletionSource<int> firstByte = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();
            await CompleteHandshakeAsync(stream);

            byte[] buffer = new byte[256];
            int read = await stream.ReadAsync(buffer);
            _ = firstByte.TrySetResult(read > 0 ? buffer[0] : -1);

            await SendServerFrameAsync(stream, opcode: 0x08, new byte[] { 0x03, 0xE8 });
        }, ct);

        await using WebSocketSession session = new WebSocketSession(
            new TransportOptions { Address = "127.0.0.1", Port = port, AutoReconnectEnabled = false },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        await session.ConnectAsync(ct: ct);
        session.Send(BuildUnmaskedPayload(7), encrypt: false);

        // FIN set, binary opcode.
        Assert.Equal(0x82, await firstByte.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task KeepAlive_WhenServerIsBlackholed_RaisesOnDisconnectedWithTheKeepaliveFailure()
    {
        using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Completes the upgrade, then never answers a PING.
        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();
            await CompleteHandshakeAsync(stream);
            await release.Task;
        }, TestContext.Current.CancellationToken);

        await using WebSocketSession session = new WebSocketSession(
            new TransportOptions
            {
                Address = "127.0.0.1",
                Port = port,
                AutoReconnectEnabled = false,
                KeepAliveIntervalMillis = 100,
                KeepAliveTimeoutMillis = 100,
                KeepAliveMissThreshold = 1
            },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        TaskCompletionSource<Exception> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnDisconnected += (_, ex) => _ = disconnected.TrySetResult(ex);

        try
        {
            await session.ConnectAsync(ct: TestContext.Current.CancellationToken);

            Exception ex = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Contains("Keepalive failed", ex.InnerException?.Message, StringComparison.Ordinal);
        }
        finally
        {
            release.TrySetResult();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ConnectAsync_WithIPv6LoopbackLiteral_UsesBracketedHostInsteadOfUriFormatException()
    {
        using TcpListener listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            using NetworkStream stream = client.GetStream();
            await CompleteHandshakeAsync(stream);
            byte[] drain = new byte[64];
            try
            {
                _ = await stream.ReadAsync(drain);
            }
            catch
            {
                // Ignore disconnect during cleanup
            }
        }, TestContext.Current.CancellationToken);

        await using WebSocketSession session = new WebSocketSession(
            new TransportOptions
            {
                Address = "::1",
                Port = port,
                AutoReconnectEnabled = false,
                ConnectTimeoutMillis = 3000
            },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        await session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        Assert.True(session.IsConnected);

        await session.DisconnectAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private static byte[] BuildUnmaskedPayload(byte marker)
    {
        byte[] payload = new byte[16];
        payload[11] = marker;
        return payload;
    }

    private static async Task CompleteHandshakeAsync(NetworkStream stream)
    {
        byte[] buf = new byte[4096];
        int total = 0;
        string text = string.Empty;
        while (!text.Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await stream.ReadAsync(buf.AsMemory(total));
            if (n == 0)
            {
                throw new InvalidOperationException("EOF during handshake.");
            }
            total += n;
            text = Encoding.ASCII.GetString(buf, 0, total);
        }

        string key = string.Empty;
        foreach (string line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            {
                key = line["Sec-WebSocket-Key:".Length..].Trim();
                break;
            }
        }

        string accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

        string reply =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
        await stream.FlushAsync();
    }

    private static async Task SendServerFrameAsync(NetworkStream stream, byte opcode, ReadOnlyMemory<byte> payload)
    {
        byte[] header = [(byte)(0x80 | (opcode & 0x0F)), (byte)payload.Length];
        await stream.WriteAsync(header);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload);
        }
        await stream.FlushAsync();
    }

    private sealed class TestDispatcher : IThreadDispatcher
    {
        private int _postCount;
        private readonly Lock _queueLock = new();
        private Task _tail = Task.CompletedTask;
        public int PostCount => Volatile.Read(ref _postCount);

        public void Post(Action action)
        {
            _ = Interlocked.Increment(ref _postCount);
            lock (_queueLock)
            {
                _tail = _tail.ContinueWith(
                    static (_, state) => ((Action)state!)(),
                    action,
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }
        }

        public Task DrainAsync()
        {
            lock (_queueLock)
            {
                return _tail;
            }
        }
    }
}
