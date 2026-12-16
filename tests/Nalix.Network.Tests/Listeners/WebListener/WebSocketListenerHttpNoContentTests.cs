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
using Nalix.Network.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

/// <summary>
/// Sends a request to an HTTP route whose handler writes a body and checks what goes on the wire for a status that
/// carries content and for one that does not.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerHttpNoContentTests
{
    private sealed class StubWebSocketListener : WebSocketListenerBase
    {
        public StubWebSocketListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12355, "/ws", protocol, hub, guard) { }
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenRouteAnswers304WithBody_SendsHeaderWithoutBody()
    {
        string response = await SendRouteRequestAsync(304);

        response.Should().Be("HTTP/1.1 304 Not Modified\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
    }

    [Fact]
    public async Task ProcessAcceptedSocket_WhenRouteAnswers200WithBody_SendsBody()
    {
        string response = await SendRouteRequestAsync(200);

        response.Should().StartWith("HTTP/1.1 200 OK\r\n");
        response.Should().EndWith("Content-Length: 5\r\nConnection: close\r\n\r\nstale");
    }

    private static async Task<string> SendRouteRequestAsync(int statusCode)
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        _ = guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);

        using StubWebSocketListener listener = new(Substitute.For<IProtocol>(), Substitute.For<IConnectionHub>(), guard);
        listener.MapGet("/api/item", (in HttpRequestView request, ref HttpResponseWriter response) =>
        {
            response.StatusCode = statusCode;
            response.Write("stale"u8);
        });

        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        Task<Socket> acceptTask = Task.Run(() => acceptor.Accept());

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        using Socket server = await acceptTask;

        _ = listener.ProcessAcceptedSocket(server, ObjectPoolManager.Shared.Get<PooledAcceptContext>());

        _ = await client.SendAsync(Encoding.ASCII.GetBytes("GET /api/item HTTP/1.1\r\nHost: a\r\n\r\n"), SocketFlags.None);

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

        return Encoding.ASCII.GetString(received.ToArray());
    }
}
