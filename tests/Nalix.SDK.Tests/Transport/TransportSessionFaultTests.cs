// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport;

/// <summary>A stream session ends a failed connection completely, whatever the application's handlers throw.</summary>
[Collection(TestCollections.RealServer)]
public sealed class TransportSessionFaultTests
{
    private const string ErrorHandlerFailed = "The OnError handler failed.";
    private const string DisconnectHandlerFailed = "The OnDisconnected handler failed.";

    public enum Transport
    {
        Tcp,
        WebSocket
    }

    public enum Fault
    {
        ServerResets,
        MessageHandlerThrows,
        KeepAliveUnanswered
    }

    public static TheoryData<Transport, Fault, bool> Faults()
    {
        TheoryData<Transport, Fault, bool> data = [];
        foreach (Transport transport in Enum.GetValues<Transport>())
        {
            foreach (Fault fault in Enum.GetValues<Fault>())
            {
                data.Add(transport, fault, false);
                data.Add(transport, fault, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public async Task OnError_WhenItsHandlerThrows_StillEndsTheConnection(Transport transport, Fault fault, bool reconnect)
    {
        using CancellationTokenSource deadline = Deadline();
        using Peer peer = new(transport);
        await using TransportSession session = Session(transport, options =>
        {
            options.AutoReconnectEnabled = reconnect;
            options.ReconnectBaseDelayMillis = 1;
            options.ReconnectMaxAttempts = 1;
            options.KeepAliveIntervalMillis = fault == Fault.KeepAliveUnanswered ? 50 : 0;
            options.KeepAliveTimeoutMillis = 100;
            options.KeepAliveMissThreshold = 1;
        });
        Link link = await ConnectAsync(session, peer, deadline.Token);

        int disconnects = 0;
        TaskCompletionSource disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.OnError += static (_, _) => throw new InvalidOperationException(ErrorHandlerFailed);
        session.OnDisconnected += (_, _) =>
        {
            _ = Interlocked.Increment(ref disconnects);
            _ = disconnected.TrySetResult();
        };
        using Control ping = new();
        ping.Initialize(ControlType.PING);
        Task<Control> request = session.RequestAsync<Control>(
            ping, RequestOptions.Default.WithTimeout(60_000), static c => c.Type == ControlType.PONG, deadline.Token).AsTask();

        switch (fault)
        {
            case Fault.ServerResets:
                link.Reset();
                break;
            case Fault.MessageHandlerThrows:
                session.OnMessageReceived += static (_, _) => throw new InvalidOperationException("The message handler failed.");
                using (TimeSync message = new())
                {
                    await link.SendAsync(message.Serialize(), deadline.Token);
                }

                break;
            default:
                break; // Nobody answers the pings.
        }

        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20), deadline.Token);
        _ = await Assert.ThrowsAsync<NetworkException>(() => request.WaitAsync(TimeSpan.FromSeconds(20), deadline.Token));
        if (fault != Fault.ServerResets)
        {
            await link.WaitForEndAsync(deadline.Token);
        }

        if (reconnect)
        {
            _ = await peer.AcceptAsync(deadline.Token);
        }
        else
        {
            Assert.False(session.IsConnected);
            Assert.False(session.ReconnectSupervisor.IsReconnecting);
        }

        Assert.Equal(1, Volatile.Read(ref disconnects));
    }

    [Theory]
    [InlineData(Transport.Tcp, true, false)]
    [InlineData(Transport.Tcp, false, true)]
    [InlineData(Transport.Tcp, true, true)]
    [InlineData(Transport.WebSocket, true, false)]
    [InlineData(Transport.WebSocket, false, true)]
    [InlineData(Transport.WebSocket, true, true)]
    public async Task DisconnectAsync_WhenAHandlerThrows_ClosesTheSocketAndThrowsWhatTheFirstHandlerThrew(
        Transport transport, bool errorHandlerThrows, bool disconnectHandlerThrows)
    {
        using CancellationTokenSource deadline = Deadline();
        using Peer peer = new(transport);
        await using TransportSession session = Session(transport, static options => options.AutoReconnectEnabled = true);
        Link link = await ConnectAsync(session, peer, deadline.Token);

        List<string> events = [];
        session.OnError += (_, _) =>
        {
            events.Add("error");
            Throw(errorHandlerThrows, ErrorHandlerFailed);
        };
        session.OnDisconnected += (_, _) =>
        {
            events.Add("disconnected");
            Throw(disconnectHandlerThrows, DisconnectHandlerFailed);
        };
        HttpMessageInvoker? invoker = null;
        if (transport == Transport.WebSocket)
        {
#pragma warning disable CA2000 // The session disposes the invoker it holds.
            invoker = new HttpMessageInvoker(new HttpClientHandler());
#pragma warning restore CA2000
            Field(session, "_connectInvoker").SetValue(session, invoker);
        }

        // The disconnect meets an error of its own: the source it cancels is disposed already.
        FieldInfo loopCts = Field(session, "_loopCts");
        using CancellationTokenSource running = (CancellationTokenSource)loopCts.GetValue(session)!;
        CancellationTokenSource disposed = new();
        disposed.Dispose();
        loopCts.SetValue(session, disposed);

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(session.DisconnectAsync);

        Assert.Equal(errorHandlerThrows ? ErrorHandlerFailed : DisconnectHandlerFailed, thrown.Message);
        Assert.Equal(["error", "disconnected"], events);
        Assert.False(session.IsConnected);
        Assert.False(session.ReconnectSupervisor.IsReconnecting);
        await link.WaitForEndAsync(deadline.Token);
        if (invoker is not null)
        {
            using HttpRequestMessage message = new(HttpMethod.Get, "http://127.0.0.1:1/");
            _ = await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.SendAsync(message, deadline.Token));
        }
    }

    [Theory]
    [InlineData(Transport.Tcp)]
    [InlineData(Transport.WebSocket)]
    public async Task HandleError_TwiceForOneSocket_ReportsOnce(Transport transport)
    {
        using CancellationTokenSource deadline = Deadline();
        using Peer peer = new(transport);
        await using TransportSession session = Session(transport, static _ => { });
        _ = await ConnectAsync(session, peer, deadline.Token);
        object socket = Field(session, "_socket").GetValue(session)!;
        MethodInfo handleError = session.GetType().GetMethod("HandleError", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // The second report arrives while the first is still with the application: both saw the current socket.
        List<string> reports = [];
        session.OnError += (_, error) =>
        {
            reports.Add(error.Message);
            if (reports.Count == 1)
            {
                _ = handleError.Invoke(session, [new IOException("writer"), socket]);
            }
        };
        int disconnects = 0;
        session.OnDisconnected += (_, _) => Interlocked.Increment(ref disconnects);

        _ = handleError.Invoke(session, [new IOException("reader"), socket]);

        Assert.Equal(["reader"], reports);
        await session.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref disconnects));
    }

    private static void Throw(bool throws, string message)
    {
        if (throws)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static FieldInfo Field(TransportSession session, string name)
        => session.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static CancellationTokenSource Deadline()
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        source.CancelAfter(TimeSpan.FromSeconds(60));
        return source;
    }

    private static TransportSession Session(Transport transport, Action<TransportOptions> configure)
    {
        TransportOptions options = new() { CompressionEnabled = false };
        configure(options);
        return transport == Transport.Tcp
            ? new TcpSession(options)
            : new WebSocketSession(options, new WebSocketTransportOptions { SubProtocol = string.Empty });
    }

    private static async Task<Link> ConnectAsync(TransportSession session, Peer peer, CancellationToken ct)
    {
        Task<Link> accept = peer.AcceptAsync(ct);
        await session.ConnectAsync("127.0.0.1", peer.Port, ct);
        return await accept;
    }

    /// <summary>The server's end of the sessions under test, which speaks only as much as a test makes it.</summary>
    private sealed class Peer : IDisposable
    {
        private readonly Transport _transport;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<Socket> _accepted = [];

        public Peer(Transport transport)
        {
            _transport = transport;
            _listener.Start();
        }

        public ushort Port => (ushort)((IPEndPoint)_listener.LocalEndpoint).Port;

        public async Task<Link> AcceptAsync(CancellationToken ct)
        {
            Socket socket = await _listener.AcceptSocketAsync(ct);
            _accepted.Add(socket);
            if (_transport == Transport.Tcp)
            {
                return new Link(socket, null);
            }

            NetworkStream stream = new(socket);
            await UpgradeAsync(stream, ct);
            return new Link(socket, WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true }));
        }

        public void Dispose()
        {
            _accepted.ForEach(static socket => socket.Dispose());
            _listener.Dispose();
        }

        private static async Task UpgradeAsync(NetworkStream stream, CancellationToken ct)
        {
            using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
            string key = string.Empty;
            while (await reader.ReadLineAsync(ct) is { Length: > 0 } line)
            {
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                {
                    key = line["Sec-WebSocket-Key:".Length..].Trim();
                }
            }

            string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), ct);
        }
    }

    private sealed class Link(Socket socket, WebSocket? webSocket)
    {
        public void Reset()
        {
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        }

        public async Task SendAsync(byte[] frame, CancellationToken ct)
        {
            if (webSocket is not null)
            {
                await webSocket.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
                return;
            }

            byte[] framed = new byte[TcpSession.HeaderSize + frame.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(framed, (ushort)framed.Length);
            frame.CopyTo(framed, TcpSession.HeaderSize);
            _ = await socket.SendAsync(framed, ct);
        }

        /// <summary>Reads until the client's end of the TCP connection is closed.</summary>
        public async Task WaitForEndAsync(CancellationToken ct)
        {
            byte[] buffer = new byte[4096];
            try
            {
                while (await socket.ReceiveAsync(buffer, ct) > 0)
                {
                }
            }
            catch (SocketException)
            {
                // Closed with unread data: the end arrives as a reset.
            }
        }
    }
}
