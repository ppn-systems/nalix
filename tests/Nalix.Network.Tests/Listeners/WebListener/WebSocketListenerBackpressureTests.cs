// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerBackpressureTests
{
    private sealed class TestWebSocketListener(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(port, "/ws/", protocol, hub, guard)
    {
        public int GetPendingUpgrades()
        {
            using MemoryStream ms = new();
            using (Utf8JsonWriter w = new(ms))
            {
                this.WriteReportData(w);
            }

            using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
            return doc.RootElement.GetProperty("WebSocket").GetProperty("PendingUpgrades").GetInt32();
        }
    }

    [Fact]
    public async Task BeginWebSocketHandshake_WhenPendingUpgradesExceedsCap_RejectsWith503()
    {
        NetworkWebSocketOptions wsOpts = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        int originalCap = wsOpts.MaxPendingUpgrades;
        string originalHost = wsOpts.Host;
        wsOpts.MaxPendingUpgrades = 2;
        wsOpts.Host = "127.0.0.1";

        ushort port = (ushort)TestPorts.Next();
        List<Socket> silentClients = [];

        try
        {
            using ConnectionHub hub = new();
            using TestWebSocketListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
            listener.Activate();

            for (int i = 0; i < 2; i++)
            {
                Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await client.ConnectAsync(IPAddress.Loopback, port);
                silentClients.Add(client);
            }

            SpinWait.SpinUntil(() => listener.GetPendingUpgrades() == 2, 5_000).Should().BeTrue();

            using Socket third = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await third.ConnectAsync(IPAddress.Loopback, port);
            third.ReceiveTimeout = 2_000;

            byte[] buf = new byte[512];
            int n = third.Receive(buf);
            string response = Encoding.ASCII.GetString(buf, 0, n);

            listener.GetPendingUpgrades().Should().BeLessThanOrEqualTo(2);
            response.Should().Contain("503 Service Unavailable",
                "excess pending HTTP upgrades beyond MaxPendingUpgrades must be rejected with 503");

            listener.Deactivate();
        }
        finally
        {
            foreach (Socket s in silentClients)
            {
                s.Dispose();
            }

            wsOpts.MaxPendingUpgrades = originalCap;
            wsOpts.Host = originalHost;
        }
    }

    [Fact]
    public async Task DynamicHttpRoute_LargePayload_DeliversEntireResponse()
    {
        NetworkWebSocketOptions wsOpts = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string originalHost = wsOpts.Host;
        wsOpts.Host = "127.0.0.1";
        ushort port = (ushort)TestPorts.Next();

        byte[] largeBody = new byte[512 * 1024];
        largeBody.AsSpan().Fill((byte)'A');

        try
        {
            using ConnectionHub hub = new();
            using TestWebSocketListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
            listener.MapGet("/big", (in req, ref writer) =>
            {
                writer.StatusCode = 200;
                writer.Write(largeBody);
            });
            listener.Activate();

            using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(IPAddress.Loopback, port);
            client.ReceiveTimeout = 5_000;

            await client.SendAsync("GET /big HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"u8.ToArray(), SocketFlags.None);

            using MemoryStream ms = new();
            byte[] buf = new byte[8192];
            while (true)
            {
                int n = client.Receive(buf);
                if (n <= 0)
                {
                    break;
                }

                ms.Write(buf, 0, n);
            }

            string all = Encoding.ASCII.GetString(ms.ToArray());
            all.Should().Contain("200 OK");
            int headerEnd = all.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            headerEnd.Should().BeGreaterThan(0);
            int bodyLength = (int)ms.Length - (headerEnd + 4);
            bodyLength.Should().Be(largeBody.Length);

            listener.Deactivate();
        }
        finally
        {
            wsOpts.Host = originalHost;
        }
    }

    private static IProtocol CreateProtocol()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        return protocol;
    }

    private static IConnectionGuard CreateAcceptingGuard()
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        return guard;
    }
}
