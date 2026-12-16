// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Network.RateLimiting;
using Nalix.Network.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

/// <summary>
/// Sends an HTTP route request through a trusted proxy (the loopback peer) with a forwarded client IP and checks that
/// the connection guard's ban and blacklist apply to that client, as they do on the WebSocket upgrade path.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerHttpRouteGuardTests
{
    private const string ClientIp = "203.0.113.7";

    private sealed class StubWebSocketListener : WebSocketListenerBase
    {
        public StubWebSocketListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12353, "/ws", protocol, hub, guard) { }
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenForwardedClientIsBanned_RespondsForbiddenWithoutRunningRoute()
    {
        using GuardScope scope = new(blacklisted: null);
        using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10 });
        guard.BanEndpoint(IPAddress.Parse(ClientIp), TimeSpan.FromHours(1));

        (string response, EndPoint? routeSaw) = await SendRouteRequestAsync(guard);

        response.Should().StartWith("HTTP/1.1 403");
        routeSaw.Should().BeNull("a banned client must not reach the route handler");
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenForwardedClientIsBlacklisted_RespondsForbiddenWithoutRunningRoute()
    {
        using GuardScope scope = new(blacklisted: ClientIp);
        using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10 });

        (string response, EndPoint? routeSaw) = await SendRouteRequestAsync(guard);

        response.Should().StartWith("HTTP/1.1 403");
        routeSaw.Should().BeNull("a blacklisted client must not reach the route handler");
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenForwardedClientIsAllowed_RunsRouteWithClientEndpoint()
    {
        using GuardScope scope = new(blacklisted: null);
        using ConnectionGuard guard = new(new ConnectionQuotaOptions { MaxConnectionsPerIpAddress = 10 });

        (string response, EndPoint? routeSaw) = await SendRouteRequestAsync(guard);

        response.Should().StartWith("HTTP/1.1 200");
        routeSaw.Should().BeOfType<IPEndPoint>().Which.Address.Should().Be(IPAddress.Parse(ClientIp));
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WithCustomGuard_RunsRouteWithClientEndpoint()
    {
        using GuardScope scope = new(blacklisted: null);
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        _ = guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        _ = guard.IsTrustedProxy(Arg.Any<IPEndPoint?>()).Returns(ci => ci.Arg<IPEndPoint?>()?.Address.Equals(IPAddress.Loopback) == true);

        (string response, EndPoint? routeSaw) = await SendRouteRequestAsync(guard);

        response.Should().StartWith("HTTP/1.1 200");
        routeSaw.Should().BeOfType<IPEndPoint>().Which.Address.Should().Be(IPAddress.Parse(ClientIp));
    }

    private static async Task<(string Response, EndPoint? RouteSaw)> SendRouteRequestAsync(IConnectionGuard guard)
    {
        EndPoint? routeSaw = null;
        using StubWebSocketListener listener = new(Substitute.For<IProtocol>(), Substitute.For<IConnectionHub>(), guard);
        listener.MapGet("/api/info", (in HttpRequestView request, ref HttpResponseWriter response) =>
        {
            routeSaw = request.RemoteEndPoint;
            response.Write("ok"u8);
        });

        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        Task<Socket> acceptTask = Task.Run(() => acceptor.Accept());

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        using Socket server = await acceptTask;

        _ = listener.ProcessAcceptedSocket(server, ObjectPoolManager.Shared.Get<PooledAcceptContext>());

        string request = $"GET /api/info HTTP/1.1\r\nHost: a\r\nX-Forwarded-For: {ClientIp}\r\n\r\n";
        _ = await client.SendAsync(Encoding.ASCII.GetBytes(request), SocketFlags.None);

        // The listener answers and closes, so read until the peer ends the stream.
        using MemoryStream received = new();
        byte[] buffer = new byte[512];
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        while (true)
        {
            int read;
            try
            {
                read = await client.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
            }
            catch (SocketException)
            {
                // A reset after the response ends the stream the same way.
                break;
            }

            if (read == 0)
            {
                break;
            }

            received.Write(buffer, 0, read);
        }

        return (Encoding.ASCII.GetString(received.ToArray()), routeSaw);
    }

    /// <summary>
    /// Enables forwarded headers, trusts the loopback peer as a proxy, keeps bans in memory and optionally
    /// blacklists one address, restoring every option on dispose.
    /// </summary>
    private sealed class GuardScope : IDisposable
    {
        private readonly ConfigurationOptionsScope<ForwardedHeadersOptions> _forwarded = new();
        private readonly ConfigurationOptionsScope<TrustedProxyOptions> _proxies = new();
        private readonly ConfigurationOptionsScope<ConnectionBlacklistStoreOptions> _blacklist = new();
        private readonly ConfigurationOptionsScope<ConnectionBanStoreOptions> _bans = new();
        private readonly string _proxiesPath;
        private readonly string _blacklistPath;

        public GuardScope(string? blacklisted)
        {
            _forwarded.Options.Enabled = true;
            _forwarded.Options.ClientIpHeader = ForwardedClientIpHeader.XForwardedFor;
            _bans.Options.Enabled = false;

            _proxies.Options.StoreFileName = $"trusted_proxies_route_{Guid.NewGuid():N}.txt";
            _proxies.Options.MaxTrustedProxies = 10;
            _proxiesPath = WriteConfigFile(_proxies.Options.StoreFileName, "127.0.0.1");

            _blacklist.Options.Enabled = true;
            _blacklist.Options.StoreFileName = $"blacklist_route_{Guid.NewGuid():N}.txt";
            _blacklist.Options.MaxBlacklistedIps = 10;
            _blacklistPath = WriteConfigFile(_blacklist.Options.StoreFileName, blacklisted ?? "# none");
        }

        public void Dispose()
        {
            File.Delete(_proxiesPath);
            File.Delete(_blacklistPath);
            _bans.Dispose();
            _blacklist.Dispose();
            _proxies.Dispose();
            _forwarded.Dispose();
        }

        private static string WriteConfigFile(string fileName, string line)
        {
            string path = Path.Combine(Nalix.Environment.IO.Directories.ConfigurationDirectory, fileName);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, [line]);
            return path;
        }
    }
}
