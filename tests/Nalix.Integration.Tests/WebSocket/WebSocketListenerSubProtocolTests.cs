// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Xunit;
using Nalix.Tests.Shared;

namespace Nalix.Integration.Tests.WebSocket;

/// <summary>
/// Verifies the 101 handshake response carries the negotiated subprotocol, whatever its length.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerSubProtocolTests : IDisposable
{
    private readonly NetworkConfigSnapshot _configSnapshot = new();
    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"nalix-ws-subprotocol-{Guid.NewGuid():N}.private");

    public WebSocketListenerSubProtocolTests()
        => File.WriteAllText(_certificatePath, "0000000000000000000000000000000000000000000000000000000000000001");

    [Theory]
    [InlineData(8)]
    [InlineData(200)]
    [InlineData(1000)]
    public async Task Upgrade_WithConfiguredSubProtocolRequested_Returns101WithSubProtocol(int subProtocolLength)
    {
        string subProtocol = "nalix." + new string('v', subProtocolLength);
        NetworkWebSocketOptions wsOptions = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string originalSubProtocol = wsOptions.SubProtocol;

        try
        {
            ushort port = (ushort)TestPorts.Next();
            NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
            builder.Configure<NetworkWebSocketOptions>(o =>
            {
                o.Host = "127.0.0.1";
                o.SubProtocol = subProtocol;
            });
            builder.UseSecureConnections(_certificatePath);
            builder.UseConnectionHub(new ConnectionHub());
            builder.MapWebSocket<WebSocketListenerHealthCheckTests.HealthTestProtocol>()
                   .OnPort(port)
                   .WithPath("/ws")
                   .WithFactory(_ => new WebSocketListenerHealthCheckTests.HealthTestProtocol());

            using NetworkApplication app = builder.Build();
            await app.ActivateAsync();

            try
            {
                using Socket socket = await ConnectWithDeadlineAsync(port);
                string request =
                    "GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n" +
                    $"Sec-WebSocket-Protocol: {subProtocol}\r\n\r\n";
                await socket.SendAsync(Encoding.ASCII.GetBytes(request), SocketFlags.None);

                string response = await ReceiveHeadersAsync(socket);

                Assert.StartsWith("HTTP/1.1 101", response, StringComparison.Ordinal);
                Assert.Contains("\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n", response, StringComparison.Ordinal);
                Assert.Contains($"\r\nSec-WebSocket-Protocol: {subProtocol}\r\n\r\n", response, StringComparison.Ordinal);
            }
            finally
            {
                await app.DeactivateAsync();
            }
        }
        finally
        {
            wsOptions.SubProtocol = originalSubProtocol;
        }
    }

    private static async Task<string> ReceiveHeadersAsync(Socket socket)
    {
        byte[] buffer = new byte[4096];
        int total = 0;
        using System.Threading.CancellationTokenSource cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (total < buffer.Length)
        {
            int read;
            try
            {
                read = await socket.ReceiveAsync(buffer.AsMemory(total), SocketFlags.None, cts.Token);
            }
            catch (SocketException)
            {
                read = 0;
            }

            if (read == 0)
            {
                break;
            }

            total += read;
            if (Encoding.ASCII.GetString(buffer, 0, total).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }

        return Encoding.ASCII.GetString(buffer, 0, total);
    }

    private static async Task<Socket> ConnectWithDeadlineAsync(ushort port)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                return socket;
            }
            catch (SocketException) when (DateTime.UtcNow < deadline)
            {
                socket.Dispose();
                await Task.Delay(20);
            }
        }
    }

    public void Dispose()
    {
        _configSnapshot.Dispose();
        try
        {
            if (File.Exists(_certificatePath))
            {
                File.Delete(_certificatePath);
            }
        }
        catch { }
        InstanceManager.Instance.Clear(dispose: false);
    }
}
