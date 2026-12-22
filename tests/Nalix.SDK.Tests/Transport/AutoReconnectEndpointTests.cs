// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

public sealed class AutoReconnectEndpointTests
{
    [Fact]
    public async Task AutoReconnect_WhenConnectedToExplicitEndpoint_ReconnectsToThatEndpoint()
    {
        System.Net.Sockets.TcpListener server = new(IPAddress.Loopback, 0);
        server.Start();
        int serverPort = ((IPEndPoint)server.LocalEndpoint).Port;

        try
        {
            // The configured port has no listener: only the endpoint passed to ConnectAsync reaches the server.
            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)GetUnusedPort(),
                AutoReconnectEnabled = true,
                ReconnectBaseDelayMillis = 50,
                ReconnectMaxDelayMillis = 100,
                ConnectTimeoutMillis = 1000,
                ResumeEnabled = false,
            });

            await session.ConnectAsync("127.0.0.1", (ushort)serverPort);
            using (Socket first = await server.AcceptSocketAsync().WaitAsync(TimeSpan.FromSeconds(10)))
            {
                first.Close(); // the server drops the connection
            }

            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(20));
            Socket? second = null;
            try
            {
                second = await server.AcceptSocketAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
            }

            using (second)
            {
                Assert.True(second is not null, "auto-reconnect must dial the endpoint the session was connected to, not the configured one");
            }

            await session.DisconnectAsync();
        }
        finally
        {
            server.Stop();
        }
    }

    private static int GetUnusedPort()
    {
        using Socket probe = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }
}
