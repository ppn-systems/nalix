// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerStopTests
{
    private sealed class TestWebSocketListener(ushort port, CountingProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(port, "/ws/", protocol, hub, guard);

    [Fact]
    public async Task Deactivate_WithIdleAndHalfReceivedConnections_ClosesThemAllAndReturnsEveryBuffer()
    {
        using ConfigurationOptionsScope<NetworkWebSocketOptions> scope = new();
        scope.Options.Host = "127.0.0.1";
        scope.Options.MaxMessageSize = 1024 * 1024;
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        _ = guard.TryAccept(Arg.Any<System.Net.IPEndPoint>()).Returns(true);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        ClientWebSocket[] clients = [.. Enumerable.Range(0, 200).Select(_ => new ClientWebSocket())];
        using SpyBufferPool pool = SpyBufferPool.Install();
        try
        {
            ushort port = (ushort)TestPorts.Next();
            CountingProtocol protocol = new();
            using ConnectionHub hub = new();
            using TestWebSocketListener listener = new(port, protocol, hub, guard);
            listener.Activate();

            foreach (ClientWebSocket client in clients)
            {
                await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/"), deadline.Token);
            }

            // Half of them are left in the middle of a message that is larger than the receive buffer.
            byte[] half = new byte[40_000];
            foreach (ClientWebSocket client in clients.Take(100))
            {
                await client.SendAsync(half, WebSocketMessageType.Binary, endOfMessage: false, deadline.Token);
            }

            await Wait.UntilAsync(() => protocol.Accepted.Count == clients.Length
                && protocol.Accepted.Sum(c => ((IConnectionTrafficMetrics)c).BytesReceived) == 100L * half.Length);
            IConnection[] connections = [.. protocol.Accepted];

            Task<WebSocketCloseStatus?>[] statuses = [.. clients.Select(client => AnswerCloseAsync(client, deadline.Token))];
            listener.Deactivate();

            Assert.All(await Task.WhenAll(statuses), status => Assert.Equal(WebSocketCloseStatus.EndpointUnavailable, status));
            await Wait.UntilAsync(() => connections.All(c => ((WebSocketConnection)c).IsDisposed) && pool.Outstanding == 0);
        }
        finally
        {
            foreach (ClientWebSocket client in clients)
            {
                client.Dispose();
            }
        }
    }

    private static async Task<WebSocketCloseStatus?> AnswerCloseAsync(ClientWebSocket client, CancellationToken cancellationToken)
    {
        WebSocketReceiveResult result = await client.ReceiveAsync(new ArraySegment<byte>(new byte[256]), cancellationToken);
        await client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken);
        return result.CloseStatus;
    }
}
