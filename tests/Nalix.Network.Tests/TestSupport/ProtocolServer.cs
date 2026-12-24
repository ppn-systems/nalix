// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Datagram;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Tests.Shared;
using NSubstitute;

namespace Nalix.Network.Tests.TestSupport;

/// <summary>The transports a listener can serve.</summary>
public enum TransportKind
{
    Tcp,
    WebSocket,
    Datagram
}

/// <summary>A test client with its own framing, so it counts messages independently of the server.</summary>
internal interface ITestClient : IDisposable
{
    Task SendAsync(byte[] message);

    /// <summary>Reads until <paramref name="count"/> more messages arrived from the server.</summary>
    Task ReceiveAsync(int count);
}

/// <summary>A real listener of one transport on loopback, and the clients connected to it.</summary>
internal sealed class ProtocolServer : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly CountingProtocol _protocol;
    private readonly TransportKind _kind;
    private readonly ConnectionHub _hub = new();
    private readonly List<ITestClient> _clients = [];
    private readonly TcpListenerBase? _tcp;
    private readonly WebSocketListenerBase? _webSocket;
    private readonly DatagramListener? _datagram;
    private readonly string _previousHost;
    private readonly ushort _port;

    private readonly bool _proxied;

    /// <param name="kind">The transport to serve.</param>
    /// <param name="protocol">The protocol behind the listener.</param>
    /// <param name="proxied">TCP only: every client opens with a PROXY header. The options must enable it.</param>
    public ProtocolServer(TransportKind kind, CountingProtocol protocol, bool proxied = false)
    {
        _proxied = proxied;
        _kind = kind;
        _protocol = protocol;

        NetworkWebSocketOptions webSocketOptions = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        _previousHost = webSocketOptions.Host;

        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        _ = guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        _ = guard.IsTrustedProxy(Arg.Any<IPEndPoint>()).Returns(true);

        switch (kind)
        {
            case TransportKind.Tcp:
                _port = (ushort)TestPorts.Next();
                _tcp = new TcpServer(_port, protocol, _hub, guard);
                _tcp.Activate();
                break;
            case TransportKind.WebSocket:
                webSocketOptions.Host = "127.0.0.1";
                _port = (ushort)TestPorts.Next();
                _webSocket = new WebSocketServer(_port, protocol, _hub, guard);
                _webSocket.Activate();
                break;
            default:
                _datagram = new DatagramListener(0, protocol, _hub, new PassThroughProtectionFactory());
                _datagram.Activate();
                _port = _datagram.Port;
                break;
        }
    }

    public ConnectionHub Hub => _hub;

    /// <summary>Connects a client and returns it with the server side of its connection.</summary>
    public async Task<(ITestClient Client, IConnection Connection)> ConnectAsync()
    {
        int accepted = _protocol.Accepted.Count;
        ITestClient client = _kind switch
        {
            TransportKind.Tcp => await TcpTestClient.ConnectAsync(_port, _proxied),
            TransportKind.WebSocket => await WebSocketTestClient.ConnectAsync(_port),
            _ => DatagramTestClient.Connect(_datagram!, _port)
        };
        _clients.Add(client);

        await Wait.UntilAsync(() => _protocol.Accepted.Count > accepted);
        return (client, _protocol.Accepted.ToArray()[accepted]);
    }

    public void Dispose()
    {
        foreach (ITestClient client in _clients)
        {
            client.Dispose();
        }

        _tcp?.Dispose();
        _webSocket?.Dispose();
        _datagram?.Dispose();
        _hub.Dispose();
        ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Host = _previousHost;
    }

    private sealed class TcpServer(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : TcpListenerBase(port, protocol, hub, guard);

    private sealed class WebSocketServer(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(port, "/ws/", protocol, hub, guard);
}

/// <summary>Polls a condition with a deadline.</summary>
internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition)
    {
        long deadline = System.Environment.TickCount64 + (long)ProtocolServer.Timeout.TotalMilliseconds;
        while (!condition())
        {
            if (System.Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("The condition was not met in time.");
            }

            await Task.Delay(5);
        }
    }
}

internal sealed class TcpTestClient : ITestClient
{
    private const int PrefixSize = sizeof(ushort);

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

    public static async Task<TcpTestClient> ConnectAsync(ushort port, bool proxied = false)
    {
        TcpTestClient client = new();
        await client._socket.ConnectAsync(IPAddress.Loopback, port).WaitAsync(ProtocolServer.Timeout);
        if (proxied)
        {
            byte[] header = "PROXY TCP4 203.0.113.7 198.51.100.1 40000 443\r\n"u8.ToArray();
            _ = await client._socket.SendAsync(header, SocketFlags.None).WaitAsync(ProtocolServer.Timeout);
        }

        return client;
    }

    public async Task SendAsync(byte[] message)
    {
        byte[] frame = new byte[PrefixSize + message.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        message.CopyTo(frame, PrefixSize);
        _ = await _socket.SendAsync(frame, SocketFlags.None).WaitAsync(ProtocolServer.Timeout);
    }

    public async Task ReceiveAsync(int count)
    {
        byte[] prefix = new byte[PrefixSize];
        for (int i = 0; i < count; i++)
        {
            await this.ReadExactlyAsync(prefix);
            await this.ReadExactlyAsync(new byte[BinaryPrimitives.ReadUInt16LittleEndian(prefix) - PrefixSize]);
        }
    }

    public void Dispose() => _socket.Dispose();

    private async Task ReadExactlyAsync(byte[] buffer)
    {
        for (int read = 0; read < buffer.Length;)
        {
            int received = await _socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None).AsTask().WaitAsync(ProtocolServer.Timeout);
            if (received == 0)
            {
                throw new InvalidOperationException("The server closed the connection.");
            }

            read += received;
        }
    }
}

internal sealed class WebSocketTestClient : ITestClient
{
    private readonly ClientWebSocket _socket = new();

    public static async Task<WebSocketTestClient> ConnectAsync(ushort port)
    {
        WebSocketTestClient client = new();
        await client._socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/"), CancellationToken.None).WaitAsync(ProtocolServer.Timeout);
        return client;
    }

    public Task SendAsync(byte[] message)
        => _socket.SendAsync(message, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None).WaitAsync(ProtocolServer.Timeout);

    public async Task ReceiveAsync(int count)
    {
        byte[] buffer = new byte[4096];
        for (int i = 0; i < count;)
        {
            WebSocketReceiveResult result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None)
                .WaitAsync(ProtocolServer.Timeout);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException("The server closed the connection.");
            }

            if (result.EndOfMessage)
            {
                i++;
            }
        }
    }

    public void Dispose() => _socket.Dispose();
}

/// <summary>A datagram client: the client side of the engine over a UDP socket, driven by one background thread.</summary>
internal sealed class DatagramTestClient : ITestClient, IDatagramEngineHandler
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Lock _lock = new();
    private readonly DatagramEngine _engine;
    private readonly SocketAddress _server;
    private readonly Thread _pump;
    private int _received;
    private int _claimed;
    private volatile bool _stopped;

    private DatagramTestClient(DatagramListener listener, ushort port)
    {
        byte[] secret = new byte[32];
        RandomNumberGenerator.Fill(secret);

        IConnection stream = Substitute.For<IConnection>();
        _ = stream.ConnectionId.Returns((ulong)Random.Shared.NextInt64(1, long.MaxValue));
        _ = stream.Level.Returns(PermissionLevel.ESTABLISHED);
        _ = stream.Algorithm.Returns(CipherSuiteType.Chacha20Poly1305);
        _ = stream.Secret.Returns(new Bytes32(secret));

        DatagramTicketInfo ticket = listener.IssueTicket(stream);
        DatagramEngineOptions options = new();
        _engine = new DatagramEngine(
            options, DatagramPeerLimits.From(options), new PassThroughProtection(), ticket.ConnectionId,
            isServer: false, this, DatagramEngine.NowMicros());

        _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _socket.ReceiveBufferSize = 1 << 20;
        _server = new IPEndPoint(IPAddress.Loopback, port).Serialize();
        _pump = new Thread(this.Pump) { IsBackground = true };
        _pump.Start();
    }

    public static DatagramTestClient Connect(DatagramListener listener, ushort port) => new(listener, port);

    public Task SendAsync(byte[] message)
    {
        lock (_lock)
        {
            if (!_engine.TrySend(message, DeliveryMethod.ReliableOrdered, 0, 0, DatagramEngine.NowMicros()))
            {
                throw new InvalidOperationException("The datagram engine refused the message.");
            }
        }

        return Task.CompletedTask;
    }

    public async Task ReceiveAsync(int count)
    {
        _claimed += count;
        await Wait.UntilAsync(() => Volatile.Read(ref _received) >= _claimed);
    }

    void IDatagramEngineHandler.OnMessage(BufferLease message, DeliveryMethod method, byte channel)
    {
        message.Dispose();
        _ = Interlocked.Increment(ref _received);
    }

    void IDatagramEngineHandler.OnClosed(DatagramCloseCode code, ulong applicationCode, string reason, bool remote)
    {
    }

    public void Dispose()
    {
        _stopped = true;
        _pump.Join();
        _engine.Dispose();
        _socket.Dispose();
    }

    private void Pump()
    {
        byte[] outgoing = new byte[DatagramEngine.MaxDatagramSize];
        byte[] incoming = new byte[2048];
        IPEndPoint target = (IPEndPoint)new IPEndPoint(IPAddress.Any, 0).Create(_server);

        while (!_stopped)
        {
            bool readable = _socket.Poll(2_000, SelectMode.SelectRead);
            lock (_lock)
            {
                while (readable && _socket.Available > 0)
                {
                    int length = _socket.Receive(incoming);
                    _ = _engine.Receive(incoming.AsSpan(0, length), _server, DatagramEngine.NowMicros());
                }

                _engine.OnTimer(DatagramEngine.NowMicros());

                int produced;
                while ((produced = _engine.Poll(outgoing, DatagramEngine.NowMicros(), out _)) > 0)
                {
                    _ = _socket.SendTo(outgoing, 0, produced, SocketFlags.None, target);
                }
            }
        }
    }
}

/// <summary>No cryptography: these tests are about counting.</summary>
internal sealed class PassThroughProtectionFactory : IDatagramProtectionFactory
{
    public IDatagramProtection Create(Bytes32 sessionSecret, ulong connectionId, ReadOnlySpan<byte> ticketNonce, bool isServer)
        => new PassThroughProtection();
}

internal sealed class PassThroughProtection : IDatagramProtection
{
    public int TagSize => 16;

    public bool SendKeyPhase { get; private set; }

    public void Seal(ulong packetNumber, ReadOnlySpan<byte> header, ReadOnlySpan<byte> plaintext, Span<byte> destination)
    {
        plaintext.CopyTo(destination);
        destination.Slice(plaintext.Length, this.TagSize).Clear();
    }

    public bool TryOpen(ulong packetNumber, bool keyPhase, ReadOnlySpan<byte> header, ReadOnlySpan<byte> ciphertextAndTag, Span<byte> plaintext)
    {
        if (ciphertextAndTag.Length < this.TagSize)
        {
            return false;
        }

        ciphertextAndTag[..^this.TagSize].CopyTo(plaintext);
        return true;
    }

    public void UpdateSendKey() => this.SendKeyPhase = !this.SendKeyPhase;

    public void DiscardPreviousReceiveKey()
    {
    }

    public void Dispose()
    {
    }
}
