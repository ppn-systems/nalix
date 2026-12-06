// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Options;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Datagram;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Connections;

public sealed class ConnectionHubReliabilityTests
{
    [Fact]
    public void RegisterConnection_WhenWebSocketConnectionAlreadyDisposed_DoesNotLeakInHub()
    {
        using ConnectionHub hub = new();
        using DummyWebSocket ws = new();
        WebSocketConnection connection = new(ws, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 1234));
        connection.Dispose();

        hub.RegisterConnection(connection);

        hub.Count.Should().Be(0, "disposed WebSocketConnection must be caught by ghost check in TryRegisterCore");
    }

    [Fact]
    public void RegisterConnection_WhenDatagramConnectionAlreadyDisposed_DoesNotLeakInHub()
    {
        using ConnectionHub hub = new();
        IProtocol protocol = Substitute.For<IProtocol>();
        protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());

        using DatagramListener listener = new(0, protocol, hub, Substitute.For<IDatagramProtectionFactory>());
        IDatagramProtection protection = Substitute.For<IDatagramProtection>();
        DatagramIdentity identity = new("u1", PermissionLevel.ESTABLISHED, CipherSuiteType.Chacha20Poly1305, Bytes32.Zero, 1UL);
        DatagramConnection connection = new(listener, 99UL, protection, new DatagramEngineOptions(), protocol.OpCodeExtractor, in identity);
        connection.Dispose();

        hub.RegisterConnection(connection);

        hub.Count.Should().Be(0, "disposed DatagramConnection must be caught by ghost check in TryRegisterCore");
    }

    [Fact]
    public void WriteReportData_AndGenerateReport_ReportUpTimeInSeconds()
    {
        using ConnectionHub hub = new();

        IConnection mockConn = Substitute.For<IConnection>();
        mockConn.ConnectionId.Returns(1001UL);
        mockConn.UpTime.Returns(5_000L); // 5,000 ms == 5s
        mockConn.NetworkEndpoint.Returns(Substitute.For<INetworkEndpoint>());

        hub.RegisterConnection(mockConn);

        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            hub.WriteReportData(writer);
        }

        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        doc.RootElement.GetProperty("AverageUptimeSeconds").GetInt64().Should().Be(5);
        doc.RootElement.GetProperty("MaxUptimeSeconds").GetInt64().Should().Be(5);
        doc.RootElement.GetProperty("MinUptimeSeconds").GetInt64().Should().Be(5);

        string text = hub.GenerateReport();
        text.Should().Contain("Average Uptime     : 5s");
        text.Should().Contain("Max Connection Time: 5s");
        text.Should().Contain("Min Connection Time: 5s");
    }

    private sealed class DummyWebSocket : WebSocket
    {
        private int _state = (int)WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);
        public override string? SubProtocol => null;
        public override void Abort() => Volatile.Write(ref _state, (int)WebSocketState.Aborted);
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => new TaskCompletionSource<WebSocketReceiveResult>().Task.WaitAsync(cancellationToken);
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
