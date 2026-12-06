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

        var options = new TunnelOptions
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
        var sw = Stopwatch.StartNew();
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
}
