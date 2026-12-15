// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Nalix.Network.Protocols;
using Xunit;
using Nalix.Tests.Shared;

namespace Nalix.Integration.Tests.WebSocket;

[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerHealthCheckTests : IDisposable
{
    private readonly NetworkConfigSnapshot _configSnapshot = new();
    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"nalix-ws-health-{Guid.NewGuid():N}.private");

    public WebSocketListenerHealthCheckTests()
    {
        File.WriteAllText(_certificatePath, "0000000000000000000000000000000000000000000000000000000000000001");
    }

    private static ushort GetFreePort() => (ushort)TestPorts.Next();

    [Nalix.Abstractions.Injection.Injectable]
    internal sealed class HealthTestProtocol : Protocol
    {
        private sealed class HealthFrameProcessor : IFrameProcessor
        {
            public void ProcessFrame(object? sender, IConnectionEventArgs args) { }
        }

        private sealed class StubOpCodeExtractor : IOpCodeExtractor
        {
            public ushort Extract(ReadOnlySpan<byte> payload) => 0;
        }

        public override IFrameProcessor FrameProcessor { get; } = new HealthFrameProcessor();
        public override IOpCodeExtractor OpCodeExtractor { get; } = new StubOpCodeExtractor();

        public HealthTestProtocol()
        {
            this.SetConnectionAcceptance(true);
        }

        public override void ProcessMessage(object? sender, IConnectionEventArgs args) { }
    }

    [Theory]
    [InlineData("GET /healthz HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: kube-probe/1.28\r\n\r\n")]
    [InlineData("GET /health HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: kube-probe/1.28\r\n\r\n")]
    [InlineData("GET /livez HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: kube-probe/1.28\r\n\r\n")]
    [InlineData("GET /readyz HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: kube-probe/1.28\r\n\r\n")]
    [InlineData("GET /startupz HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: kube-probe/1.28\r\n\r\n")]
    [InlineData("GET /ping HTTP/1.1\r\nHost: 127.0.0.1\r\nUser-Agent: kube-probe/1.28\r\n\r\n")]
    [InlineData("GET /healthz HTTP/1.0\r\n\r\n")]
    public async Task HealthEndpoint_WithHealthPath_Returns200Healthy(string requestLine)
    {
        ushort port = GetFreePort();
        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Host = "127.0.0.1";

        ConnectionHub hub = new();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseSecureConnections(_certificatePath);
        builder.UseConnectionHub(hub);
        builder.MapWebSocket<HealthTestProtocol>()
               .OnPort(port)
               .WithPath("/ws/")
               .WithFactory(_ => new HealthTestProtocol());

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();
        await Task.Delay(500);

        try
        {
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port);

            await socket.SendAsync(Encoding.ASCII.GetBytes(requestLine), SocketFlags.None);

            byte[] buffer = new byte[512];
            int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
            string response = Encoding.ASCII.GetString(buffer, 0, read);

            Assert.Contains("HTTP/1.1 200 OK", response);
            Assert.Contains("Healthy", response);
            Assert.Equal(0, hub.Count); // Health probes do not register as active WebSocket connections
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    [Fact]
    public async Task VersionEndpoint_WithConfiguredVersion_ReturnsConfiguredVersion()
    {
        ushort port = GetFreePort();
        NetworkWebSocketOptions wsOpt = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        wsOpt.Host = "127.0.0.1";
        wsOpt.ServerVersion = "2.5.0-release";
        wsOpt.DevOpsBearerToken = "health-test-token-0123456789";

        ConnectionHub hub = new();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseSecureConnections(_certificatePath);
        builder.UseConnectionHub(hub);
        builder.MapWebSocket<HealthTestProtocol>()
               .OnPort(port)
               .WithPath("/ws/")
               .WithFactory(_ => new HealthTestProtocol());

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();
        await Task.Delay(500);

        try
        {
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port);

            string requestLine = "GET /version HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer health-test-token-0123456789\r\n\r\n";
            await socket.SendAsync(Encoding.ASCII.GetBytes(requestLine), SocketFlags.None);

            byte[] buffer = new byte[512];
            int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
            string response = Encoding.ASCII.GetString(buffer, 0, read);

            Assert.Contains("HTTP/1.1 200 OK", response);
            Assert.Contains("2.5.0-release", response);
            Assert.Contains("application/json", response);
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    [Fact]
    public async Task MetricsEndpoint_WhenRequested_ReturnsPrometheusFormattedMetrics()
    {
        ushort port = GetFreePort();
        NetworkWebSocketOptions wsOpt = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        wsOpt.Host = "127.0.0.1";
        wsOpt.DevOpsBearerToken = "health-test-token-0123456789";

        ConnectionHub hub = new();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseSecureConnections(_certificatePath);
        builder.UseConnectionHub(hub);
        builder.MapWebSocket<HealthTestProtocol>()
               .OnPort(port)
               .WithPath("/ws/")
               .WithFactory(_ => new HealthTestProtocol());

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();
        await Task.Delay(500);

        try
        {
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port);

            string requestLine = "GET /metrics HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer health-test-token-0123456789\r\n\r\n";
            await socket.SendAsync(Encoding.ASCII.GetBytes(requestLine), SocketFlags.None);

            byte[] buffer = new byte[1024];
            int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
            string response = Encoding.ASCII.GetString(buffer, 0, read);

            Assert.Contains("HTTP/1.1 200 OK", response);
            Assert.Contains("nalix_active_connections", response);
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    [Fact]
    public async Task CustomRoutes_WithMapGetMapPostAndMetricsOverride_WorkEndToEnd()
    {
        ushort port = GetFreePort();
        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Host = "127.0.0.1";

        ConnectionHub hub = new();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseSecureConnections(_certificatePath);
        builder.UseConnectionHub(hub);
        builder.MapWebSocket<HealthTestProtocol>()
               .OnPort(port)
               .WithPath("/ws/")
               .WithFactory(_ => new HealthTestProtocol())
               .MapGet("/status", static (in req, ref res) =>
               {
                   res.WriteJson("{\"region\":\"ap-southeast-1\",\"query\":\"" + Encoding.UTF8.GetString(req.Query) + "\"}");
               })
               .MapPost("/webhook", static (in req, ref res) =>
               {
                   res.StatusCode = 201;
                   res.Write("received:"u8);
                   res.Write(req.Body);
               })
               .MapGet("/metrics", static (in _, ref res) =>
               {
                   res.ContentType = "text/plain; version=0.0.4"u8;
                   res.Write("custom_game_rooms 42\n"u8);
               });

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();
        await Task.Delay(500);

        try
        {
            // 1. Test custom GET /status?mode=ranked
            using (Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                string req = "GET /status?mode=ranked HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n";
                await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

                byte[] buffer = new byte[1024];
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                string response = Encoding.UTF8.GetString(buffer, 0, read);

                Assert.Contains("HTTP/1.1 200 OK", response);
                Assert.Contains("application/json", response);
                Assert.Contains("\"region\":\"ap-southeast-1\"", response);
                Assert.Contains("\"query\":\"mode=ranked\"", response);
            }

            // 2. Test custom POST /webhook with body
            using (Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                string body = "{\"event\":\"reload\"}";
                string req = $"POST /webhook HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}";
                await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

                byte[] buffer = new byte[1024];
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                string response = Encoding.UTF8.GetString(buffer, 0, read);

                Assert.Contains("HTTP/1.1 201 Created", response);
                Assert.Contains("received:{\"event\":\"reload\"}", response);
            }

            // 3. Test overridden GET /metrics
            using (Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                string req = "GET /metrics HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n";
                await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

                byte[] buffer = new byte[1024];
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                string response = Encoding.UTF8.GetString(buffer, 0, read);

                Assert.Contains("HTTP/1.1 200 OK", response);
                Assert.Contains("custom_game_rooms 42", response);
            }

            // 4. Test 405 Method Not Allowed on POST /status
            using (Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                string req = "POST /status HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 0\r\n\r\n";
                await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

                byte[] buffer = new byte[1024];
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                string response = Encoding.UTF8.GetString(buffer, 0, read);

                Assert.Contains("HTTP/1.1 405 Method Not Allowed", response);
            }

            // 5. Test 404 Not Found on unknown non-WS GET request
            using (Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                string req = "GET /non-existent-route HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n";
                await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

                byte[] buffer = new byte[1024];
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                string response = Encoding.UTF8.GetString(buffer, 0, read);

                Assert.Contains("HTTP/1.1 404 Not Found", response);
            }

            // 6. Test integer overflow protection on Content-Length: 2147483647 -> 413 Payload Too Large
            using (Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                string req = "POST /webhook HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 2147483647\r\n\r\n";
                await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

                byte[] buffer = new byte[1024];
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                string response = Encoding.UTF8.GetString(buffer, 0, read);

                Assert.Contains("HTTP/1.1 413 Payload Too Large", response);
            }

            // 7. Test CL.CL request smuggling & whitespace-before-colon -> 400 Bad Request
            using (Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                string req = "POST /webhook HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 5\r\nContent-Length: 0\r\n\r\nhello";
                await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

                byte[] buffer = new byte[1024];
                int read = await socket.ReceiveAsync(buffer, SocketFlags.None);
                string response = Encoding.UTF8.GetString(buffer, 0, read);

                Assert.Contains("HTTP/1.1 400 Bad Request", response);
            }

            Assert.Equal(0, hub.Count);
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    [Fact]
    public async Task CustomRoute_With204AndWrittenBody_SendsHeaderOnly()
    {
        ushort port = GetFreePort();
        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Host = "127.0.0.1";

        ConnectionHub hub = new();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseSecureConnections(_certificatePath);
        builder.UseConnectionHub(hub);
        builder.MapWebSocket<HealthTestProtocol>()
               .OnPort(port)
               .WithPath("/ws/")
               .WithFactory(_ => new HealthTestProtocol())
               .MapPost("/ack", static (in _, ref res) =>
               {
                   res.StatusCode = 204;
                   res.Write("ignored"u8);
               });

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();
        await Task.Delay(500);

        try
        {
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port);
            string req = "POST /ack HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 0\r\n\r\n";
            await socket.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);

            // The server closes after responding, so read until the end of the stream.
            using MemoryStream received = new();
            byte[] buffer = new byte[1024];
            int read;
            while ((read = await socket.ReceiveAsync(buffer, SocketFlags.None)) > 0)
            {
                received.Write(buffer, 0, read);
            }

            string response = Encoding.ASCII.GetString(received.ToArray());

            Assert.StartsWith("HTTP/1.1 204 No Content\r\n", response, StringComparison.Ordinal);
            Assert.DoesNotContain("Content-Length", response, StringComparison.Ordinal);
            Assert.EndsWith("\r\n\r\n", response, StringComparison.Ordinal);
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    private sealed class IsolatedWebSocketListener : Nalix.Network.Listeners.Web.WebSocketListenerBase
    {
        public IsolatedWebSocketListener(ushort port, string path, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(port, path, protocol, hub, guard)
        {
        }
    }

    [Fact]
    public async Task Handshake_WhenAbortedOrRejected_ReleasesPerIpLimiterSlots()
    {
        ushort port = GetFreePort();
        const int maxPerIp = 2;

        ConnectionQuotaOptions localQuota = new()
        {
            MaxConnectionsPerIpAddress = maxPerIp,
            ExemptLoopback = false,
            MaxConnectionsPerWindow = 2000,
            MaxConnectionsPerSubnet = 2000,
            MaxSubnetConnectionsPerWindow = 2000
        };

        NetworkWebSocketOptions wsOpt = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        wsOpt.Host = "127.0.0.1";
        wsOpt.SubProtocol = "nalix.v1";

        using Nalix.Network.RateLimiting.ConnectionGuard guard = new Nalix.Network.RateLimiting.ConnectionGuard(localQuota);
        using ConnectionHub hub = new ConnectionHub();
        using HealthTestProtocol protocol = new HealthTestProtocol();
        using IsolatedWebSocketListener listener = new IsolatedWebSocketListener(port, "/ws/", protocol, hub, guard);

        listener.Activate();
        await Task.Delay(300);

        try
        {
            // 1. Open and immediately close sockets (0-byte EOF during handshake) more times than maxPerIp
            for (int i = 0; i < maxPerIp + 2; i++)
            {
                using Socket aborted = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await aborted.ConnectAsync(IPAddress.Loopback, port);
                aborted.Close();
            }

            // 2. Send WS upgrade with mismatched SubProtocol more times than maxPerIp
            for (int i = 0; i < maxPerIp + 2; i++)
            {
                using Socket wrongProto = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await wrongProto.ConnectAsync(IPAddress.Loopback, port);
                string req =
                    "GET /ws/ HTTP/1.1\r\n" +
                    "Host: 127.0.0.1\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Sec-WebSocket-Version: 13\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
                    "Sec-WebSocket-Protocol: invalid.proto\r\n\r\n";
                await wrongProto.SendAsync(Encoding.ASCII.GetBytes(req), SocketFlags.None);
                await Task.Delay(50);
            }

            await Task.Delay(100);

            // 3. Subsequent legitimate request from the same IP must not be blocked by leaked slots
            using Socket validClient = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await validClient.ConnectAsync(IPAddress.Loopback, port);
            string healthReq = "GET /healthz HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n";
            await validClient.SendAsync(Encoding.ASCII.GetBytes(healthReq), SocketFlags.None);

            byte[] buffer = new byte[512];
            int read = await validClient.ReceiveAsync(buffer, SocketFlags.None);
            string response = Encoding.ASCII.GetString(buffer, 0, read);

            Assert.Contains("HTTP/1.1 200 OK", response);
        }
        finally
        {
            listener.Deactivate();
        }
    }

    public void Dispose()
    {
        _configSnapshot.Dispose();
        try
        {
            if (File.Exists(_certificatePath)) File.Delete(_certificatePath);
        }
        catch { }
        InstanceManager.Instance.Clear(dispose: false);
    }
}
