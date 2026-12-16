// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Nalix.Tunneling.Internal;

namespace Nalix.Tunneling.Tests;

public sealed class TunnelPipeTests
{
    [Fact]
    public async Task StartAsync_WhenPoolReturnsLargerBuffer_StillHonorsBufferSizeAndBandwidthCap()
    {
        // Request 65 bytes so ArrayPool rents >= 128 bytes. With MaxBytesPerSecond = 65 (initial burst = 65),
        // pumping 260 bytes must leave 195 bytes => ~3.0 seconds when reads are capped at bufferSize (65).
        // If ReceiveAsync ignores bufferSize and reads 128+ bytes per chunk, TokenBucket clamps charge to 65
        // and the transfer finishes far too early (~1.0s).
        using TcpListener clientIngress = new(IPAddress.Loopback, 0);
        using TcpListener backendIngress = new(IPAddress.Loopback, 0);
        clientIngress.Start();
        backendIngress.Start();

        int clientPort = ((IPEndPoint)clientIngress.LocalEndpoint).Port;
        int backendPort = ((IPEndPoint)backendIngress.LocalEndpoint).Port;

        using Socket outerClient = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket pipeBackend = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        await outerClient.ConnectAsync(IPAddress.Loopback, clientPort);
        using Socket pipeClient = await clientIngress.AcceptSocketAsync();
        await pipeBackend.ConnectAsync(IPAddress.Loopback, backendPort);
        using Socket outerBackend = await backendIngress.AcceptSocketAsync();

        TunnelOptions options = new TunnelOptions
        {
            BufferSize = 65,
            MaxBytesPerSecond = 65
        };

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task pipeTask = TunnelPipe.StartAsync(pipeClient, pipeBackend, options, cts.Token);

        byte[] sent = new byte[260];
        Random.Shared.NextBytes(sent);
        _ = await outerClient.SendAsync(sent, SocketFlags.None, cts.Token);

        byte[] received = new byte[260];
        int totalRead = 0;
        Stopwatch sw = Stopwatch.StartNew();
        while (totalRead < received.Length)
        {
            int n = await outerBackend.ReceiveAsync(received.AsMemory(totalRead), SocketFlags.None, cts.Token);
            if (n <= 0)
            {
                break;
            }
            totalRead += n;
        }
        sw.Stop();

        await cts.CancelAsync();
        try { await pipeTask; } catch (OperationCanceledException) { }

        Assert.Equal(sent, received);
        Assert.True(sw.ElapsedMilliseconds >= 2200,
            $"TunnelPipe bypassed bandwidth cap due to oversized ArrayPool slice: transferred {totalRead}B in {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task StartAsync_WhenBufferSizeExceedsBandwidthCap_StillHonorsBandwidthCap()
    {
        // MaxBytesPerSecond = 1000 (initial burst = 1000) with BufferSize = 4000: pumping 3000 bytes must leave
        // 2000 bytes to refill => ~2.0 seconds. If a single read takes all 3000 bytes, TokenBucket clamps the
        // charge to its 1000-byte capacity and the transfer finishes after ~1.0s, exceeding the cap.
        using TcpListener clientIngress = new(IPAddress.Loopback, 0);
        using TcpListener backendIngress = new(IPAddress.Loopback, 0);
        clientIngress.Start();
        backendIngress.Start();

        int clientPort = ((IPEndPoint)clientIngress.LocalEndpoint).Port;
        int backendPort = ((IPEndPoint)backendIngress.LocalEndpoint).Port;

        using Socket outerClient = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket pipeBackend = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        await outerClient.ConnectAsync(IPAddress.Loopback, clientPort);
        using Socket pipeClient = await clientIngress.AcceptSocketAsync();
        await pipeBackend.ConnectAsync(IPAddress.Loopback, backendPort);
        using Socket outerBackend = await backendIngress.AcceptSocketAsync();

        TunnelOptions options = new TunnelOptions
        {
            BufferSize = 4000,
            MaxBytesPerSecond = 1000
        };

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task pipeTask = TunnelPipe.StartAsync(pipeClient, pipeBackend, options, cts.Token);

        byte[] sent = new byte[3000];
        Random.Shared.NextBytes(sent);
        Stopwatch sw = Stopwatch.StartNew();
        _ = await outerClient.SendAsync(sent, SocketFlags.None, cts.Token);

        byte[] received = new byte[3000];
        int totalRead = 0;
        while (totalRead < received.Length)
        {
            int n = await outerBackend.ReceiveAsync(received.AsMemory(totalRead), SocketFlags.None, cts.Token);
            if (n <= 0)
            {
                break;
            }
            totalRead += n;
        }
        sw.Stop();

        await cts.CancelAsync();
        try { await pipeTask; } catch (OperationCanceledException) { }

        Assert.Equal(sent, received);
        Assert.True(sw.ElapsedMilliseconds >= 1500,
            $"TunnelPipe exceeded the bandwidth cap with BufferSize > MaxBytesPerSecond: transferred {totalRead}B in {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task StartAsync_WhenBothDirectionsCarryData_SharesOneBandwidthCap()
    {
        // MaxBytesPerSecond = 1000 (initial burst = 1000) caps the session, not each direction: 1000 bytes each way
        // is 2000 bytes, so the second 1000 must wait about a second for tokens. With a bucket per direction both
        // halves go through on their own initial bursts at once.
        using TcpListener clientIngress = new(IPAddress.Loopback, 0);
        using TcpListener backendIngress = new(IPAddress.Loopback, 0);
        clientIngress.Start();
        backendIngress.Start();

        using Socket outerClient = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket pipeBackend = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        await outerClient.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)clientIngress.LocalEndpoint).Port);
        using Socket pipeClient = await clientIngress.AcceptSocketAsync();
        await pipeBackend.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)backendIngress.LocalEndpoint).Port);
        using Socket outerBackend = await backendIngress.AcceptSocketAsync();

        TunnelOptions options = new TunnelOptions
        {
            BufferSize = 1000,
            MaxBytesPerSecond = 1000
        };

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task pipeTask = TunnelPipe.StartAsync(pipeClient, pipeBackend, options, cts.Token);

        byte[] request = new byte[1000];
        byte[] reply = new byte[1000];
        Random.Shared.NextBytes(request);
        Random.Shared.NextBytes(reply);

        Stopwatch sw = Stopwatch.StartNew();
        _ = await outerClient.SendAsync(request, SocketFlags.None, cts.Token);
        _ = await outerBackend.SendAsync(reply, SocketFlags.None, cts.Token);

        byte[][] read = await Task.WhenAll(
            ReadExactlyAsync(outerBackend, request.Length, cts.Token),
            ReadExactlyAsync(outerClient, reply.Length, cts.Token));
        sw.Stop();

        await cts.CancelAsync();
        try { await pipeTask; } catch (OperationCanceledException) { }

        Assert.Equal(request, read[0]);
        Assert.Equal(reply, read[1]);
        Assert.True(sw.ElapsedMilliseconds >= 600,
            $"TunnelPipe let each direction use the whole bandwidth cap: moved {request.Length + reply.Length}B in {sw.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task StartAsync_WhenClientSocketIsDisposedWhileThrottled_ClosesBackendAndCompletes()
    {
        using TcpListener clientIngress = new(IPAddress.Loopback, 0);
        using TcpListener backendIngress = new(IPAddress.Loopback, 0);
        clientIngress.Start();
        backendIngress.Start();

        using Socket outerClient = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket pipeBackend = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        await outerClient.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)clientIngress.LocalEndpoint).Port);
        using Socket pipeClient = await clientIngress.AcceptSocketAsync();
        await pipeBackend.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)backendIngress.LocalEndpoint).Port);
        using Socket outerBackend = await backendIngress.AcceptSocketAsync();

        // A 1000-byte burst lets the first chunk through at once; the second waits about a second for tokens.
        TunnelOptions options = new TunnelOptions
        {
            BufferSize = 1000,
            MaxBytesPerSecond = 1000
        };

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task pipeTask = TunnelPipe.StartAsync(pipeClient, pipeBackend, options, cts.Token);

        _ = await outerClient.SendAsync(new byte[2000], SocketFlags.None, cts.Token);
        byte[] firstChunk = new byte[1000];
        int totalRead = 0;
        while (totalRead < firstChunk.Length)
        {
            totalRead += await outerBackend.ReceiveAsync(firstChunk.AsMemory(totalRead), SocketFlags.None, cts.Token);
        }

        // The pump is now waiting for tokens, not inside a socket call, when its source socket goes away.
        await Task.Delay(200, cts.Token);
        pipeClient.Dispose();

        Exception? ex = await Record.ExceptionAsync(() => pipeTask.WaitAsync(cts.Token));

        Assert.Null(ex);
        Assert.True(pipeBackend.SafeHandle.IsClosed, "the backend socket was left open after the client socket was disposed");
    }

    [Fact]
    public async Task StartAsync_WhenClientHalfClosesAfterRequest_StillDeliversBackendReply()
    {
        using TcpListener clientIngress = new(IPAddress.Loopback, 0);
        using TcpListener backendIngress = new(IPAddress.Loopback, 0);
        clientIngress.Start();
        backendIngress.Start();

        using Socket outerClient = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Socket pipeBackend = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        await outerClient.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)clientIngress.LocalEndpoint).Port);
        using Socket pipeClient = await clientIngress.AcceptSocketAsync();
        await pipeBackend.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)backendIngress.LocalEndpoint).Port);
        using Socket outerBackend = await backendIngress.AcceptSocketAsync();

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        Task pipeTask = TunnelPipe.StartAsync(pipeClient, pipeBackend, new TunnelOptions(), cts.Token);

        // The client sends its whole request and then signals end of request with a send shutdown.
        byte[] request = [1, 2, 3, 4];
        _ = await outerClient.SendAsync(request, SocketFlags.None, cts.Token);
        outerClient.Shutdown(SocketShutdown.Send);

        // The backend reads the request to end of stream, and only then replies and closes.
        byte[] requestRead = await ReadToEndAsync(outerBackend, cts.Token);
        byte[] reply = [9, 8, 7];
        _ = await outerBackend.SendAsync(reply, SocketFlags.None, cts.Token);
        outerBackend.Shutdown(SocketShutdown.Send);

        byte[] replyRead = await ReadToEndAsync(outerClient, cts.Token);
        await pipeTask.WaitAsync(cts.Token);

        Assert.Equal(request, requestRead);
        Assert.Equal(reply, replyRead);
    }

    private static async Task<byte[]> ReadExactlyAsync(Socket socket, int length, CancellationToken cancellationToken)
    {
        byte[] received = new byte[length];
        int total = 0;
        while (total < length)
        {
            int n = await socket.ReceiveAsync(received.AsMemory(total), SocketFlags.None, cancellationToken);
            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        return received;
    }

    private static async Task<byte[]> ReadToEndAsync(Socket socket, CancellationToken cancellationToken)
    {
        using MemoryStream received = new();
        byte[] buffer = new byte[256];
        while (true)
        {
            int n;
            try
            {
                n = await socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);
            }
            catch (SocketException)
            {
                break;
            }

            if (n <= 0)
            {
                break;
            }

            received.Write(buffer, 0, n);
        }

        return received.ToArray();
    }
}
