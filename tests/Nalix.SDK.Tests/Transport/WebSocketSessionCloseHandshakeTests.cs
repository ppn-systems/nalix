// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

public sealed class WebSocketSessionCloseHandshakeTests
{
    [Fact]
    public async Task DisconnectAsync_ReceiveLoopRunning_SendsNormalClosureFrame()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync(testCt).AsTask();

        await using WebSocketSession session = new(
            new TransportOptions
            {
                Address = "127.0.0.1",
                Port = port,
                AutoReconnectEnabled = false,
            },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        Task connectTask = session.ConnectAsync(ct: testCt);
        using TcpClient client = await acceptTask;
        await CompleteHandshakeAsync(client.GetStream(), testCt);
        await connectTask;
        using WebSocket server = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = true });

        // The client's receive loop is now waiting for a frame; a disconnect must still end the
        // session with a close frame rather than dropping the TCP connection.
        await session.DisconnectAsync();

        using CancellationTokenSource receiveCts = CancellationTokenSource.CreateLinkedTokenSource(testCt);
        receiveCts.CancelAfter(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult result = await server.ReceiveAsync(new ArraySegment<byte>(new byte[256]), receiveCts.Token);

        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, result.CloseStatus);
        Assert.Equal("Client disconnected", result.CloseStatusDescription);
    }

    [Fact]
    public async Task DisconnectAsync_CloseFrameStuckBehindPendingSend_ReportsErrorAndDisconnects()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync(testCt).AsTask();

        await using WebSocketSession session = new(
            new TransportOptions
            {
                Address = "127.0.0.1",
                Port = port,
                AutoReconnectEnabled = false,
                CompressionEnabled = false,
            },
            new WebSocketTransportOptions { SubProtocol = string.Empty });

        TaskCompletionSource<Exception> closeError = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnError += (_, ex) =>
        {
            if (ex is OperationCanceledException)
            {
                _ = closeError.TrySetResult(ex);
            }
        };

        Task connectTask = session.ConnectAsync(ct: testCt);
        using TcpClient client = await acceptTask;
        await CompleteHandshakeAsync(client.GetStream(), testCt);
        await connectTask;

        // The server never reads, so this send fills the socket buffers and keeps the WebSocket's send side busy:
        // the close frame cannot be written within its time limit.
        Task pendingSend = session.SendAsync(new byte[64 * 1024 * 1024], encrypt: false, ct: testCt);
        while (client.Available == 0)
        {
            await Task.Delay(10, testCt);
        }

        await session.DisconnectAsync();

        Exception error = await closeError.Task.WaitAsync(TimeSpan.FromSeconds(10), testCt);
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.False(session.IsConnected);
        // The pending send must end. Where the disconnect aborted it (it usually does), the frame was not delivered
        // and the send reports that; on some platforms the socket had already accepted the whole frame.
        try
        {
            await pendingSend.WaitAsync(TimeSpan.FromSeconds(10), testCt);
        }
        catch (Nalix.Abstractions.Exceptions.NetworkException)
        {
        }
    }

    private static async Task CompleteHandshakeAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buf = new byte[4096];
        int total = 0;
        string text = string.Empty;
        while (!text.Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await stream.ReadAsync(buf.AsMemory(total), ct);
            if (n == 0)
            {
                throw new InvalidOperationException("EOF during handshake.");
            }

            total += n;
            text = Encoding.ASCII.GetString(buf, 0, total);
        }

        string key = string.Empty;
        foreach (string line in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            {
                key = line["Sec-WebSocket-Key:".Length..].Trim();
                break;
            }
        }

        string accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

        string reply =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), ct);
        await stream.FlushAsync(ct);
    }
}
