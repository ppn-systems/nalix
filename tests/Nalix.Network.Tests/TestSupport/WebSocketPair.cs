// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Transport;

namespace Nalix.Network.Tests.TestSupport;

/// <summary>
/// A server-side <see cref="WebSocketConnection"/> on a loopback socket, built as the WebSocket listener builds it but
/// with no listener, and the client at the other end.
/// </summary>
internal sealed class WebSocketPair : IFrameProcessor, IOpCodeExtractor, IDisposable
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Socket _clientSocket;
    private int _frames;

    private WebSocketPair(Socket accept)
    {
        _clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _clientSocket.Connect(accept.LocalEndPoint!);
        Socket server = accept.Accept();

        CoalescingWriteStream stream = new(new NetworkStream(server, ownsSocket: true));
        WebSocket webSocket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });

        this.Connection = new WebSocketConnection(webSocket, this, server.RemoteEndPoint!, timingWheel: null, stream);
        this.Connection.ConnectionClosed += (_, _) => _closed.TrySetResult();
        this.Connection.MessageProcessing += this.ProcessFrame;
        this.Client = WebSocket.CreateFromStream(new NetworkStream(_clientSocket), new WebSocketCreationOptions());
    }

    public WebSocketConnection Connection { get; }

    public WebSocket Client { get; }

    /// <summary>Completes when the connection raised <see cref="IConnection.ConnectionClosed"/>.</summary>
    public Task Closed => _closed.Task;

    /// <summary>Messages the connection handed to its inline handler.</summary>
    public int Frames => Volatile.Read(ref _frames);

    /// <summary>Runs inside the inline handler, on the receive loop.</summary>
    public Action? OnFrame { get; set; }

    public bool SupportsInlineProcessing => true;

    public static Socket Listen()
    {
        Socket accept = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        accept.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        accept.Listen(512);
        return accept;
    }

    public static WebSocketPair Create(Socket accept) => new(accept);

    public void Receive(CancellationToken cancellationToken) => ((IConnection)this.Connection).Transport.BeginReceive(cancellationToken);

    public Task SendAsync(byte[] message, CancellationToken cancellationToken)
        => this.Client.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);

    /// <summary>Reads the server's close frame, answers it, and returns the status it carried.</summary>
    public async Task<WebSocketCloseStatus?> ReadCloseAsync(CancellationToken cancellationToken)
    {
        WebSocketReceiveResult result = await this.Client.ReceiveAsync(new ArraySegment<byte>(new byte[256]), cancellationToken)
            .ConfigureAwait(false);
        await this.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
        return result.CloseStatus;
    }

    public ushort Extract(ReadOnlySpan<byte> payload) => 0;

    public void ProcessFrame(object? sender, IConnectionEventArgs args)
    {
        args.Dispose();
        _ = Interlocked.Increment(ref _frames);
        this.OnFrame?.Invoke();
    }

    public void Dispose()
    {
        this.Connection.Dispose();
        this.Client.Dispose();
        _clientSocket.Dispose();
    }
}
