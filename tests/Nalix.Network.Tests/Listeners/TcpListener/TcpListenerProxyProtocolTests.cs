// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Network.Internal.Protocol;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Options;
using Nalix.Network.RateLimiting;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

public sealed class TcpListenerProxyProtocolTests
{
    private sealed class ThrowingProxyTcpListener : TcpListenerBase
    {
        public ThrowingProxyTcpListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12350, protocol, hub, guard)
        {
        }

        public void BeginProxyHeaderRead(Socket socket) =>
            typeof(TcpListenerBase)
                .GetMethod("BeginProxyHeaderRead", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(this, [socket]);

        public void OnProxyReadCompleted(SocketAsyncEventArgs args) =>
            typeof(TcpListenerBase)
                .GetMethod("OnProxyReadCompleted", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(this, [null, args]);

        internal override AcceptResult ProcessProxyAcceptedSocket(Socket socket, EndPoint? realEndPoint, int headerBytesConsumed, byte[]? receiveBuffer, int bytesReceived)
            => throw new InvalidOperationException("simulated initialization failure");
    }

    private sealed class RecordingProxyTcpListener : TcpListenerBase
    {
        public RecordingProxyTcpListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
            : base(12351, protocol, hub, guard)
        {
        }

        public TaskCompletionSource<(EndPoint? RealEndPoint, int Consumed, int BytesReceived)> Accepted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void BeginProxyHeaderRead(Socket socket) =>
            typeof(TcpListenerBase)
                .GetMethod("BeginProxyHeaderRead", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(this, [socket]);

        internal override AcceptResult ProcessProxyAcceptedSocket(Socket socket, EndPoint? realEndPoint, int headerBytesConsumed, byte[]? receiveBuffer, int bytesReceived)
        {
            _ = this.Accepted.TrySetResult((realEndPoint, headerBytesConsumed, bytesReceived));

            // Pending keeps the socket open, so the client only sees a close when the header is rejected.
            return new AcceptResult(AcceptConnectionResult.Pending, null);
        }
    }

    private static async Task<(Socket Client, Socket Server)> ConnectPairAsync()
    {
        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        Task<Socket> acceptTask = Task.Run(() => acceptor.Accept());

        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        return (client, await acceptTask);
    }

    /// <summary>
    /// Builds a PROXY v2 "PROXY" command header for TCP over IPv4 (203.0.113.7:40000 -> 198.51.100.1:443)
    /// followed by a single PP2_TYPE_NOOP TLV whose value is <paramref name="noopValueLength"/> bytes.
    /// </summary>
    private static byte[] BuildV2Ipv4HeaderWithNoopTlv(int noopValueLength)
    {
        int len = 12 + 3 + noopValueLength;
        byte[] header = new byte[16 + len];
        "\r\n\r\n\0\r\nQUIT\n"u8.CopyTo(header);
        header[12] = 0x21; // version 2, PROXY command
        header[13] = 0x11; // AF_INET, STREAM
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(14, 2), (ushort)len);
        new byte[] { 203, 0, 113, 7 }.CopyTo(header, 16);
        new byte[] { 198, 51, 100, 1 }.CopyTo(header, 20);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(24, 2), 40000);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(26, 2), 443);
        header[28] = 0x04; // PP2_TYPE_NOOP
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(29, 2), (ushort)noopValueLength);
        return header;
    }

    [Fact]
    public async Task OnProxyReadCompleted_V2HeaderWithTlvsLongerThanInitialRead_AcceptsHeader()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using RecordingProxyTcpListener listener = new RecordingProxyTcpListener(protocol, hub, guard);

        (Socket client, Socket server) = await ConnectPairAsync();
        using (client)
        using (server)
        {
            byte[] header = BuildV2Ipv4HeaderWithNoopTlv(noopValueLength: 285); // 288-byte TLV, len = 300
            header.Length.Should().Be(316);

            listener.BeginProxyHeaderRead(server);
            _ = await client.SendAsync(header, SocketFlags.None);

            // Either the header is handed on, or the listener closes the socket (a zero-byte read or reset on the client).
            Task<int> closed = client.ReceiveAsync(new byte[1], SocketFlags.None);
            _ = await Task.WhenAny(listener.Accepted.Task, closed, Task.Delay(TimeSpan.FromSeconds(5)));

            listener.Accepted.Task.IsCompletedSuccessfully.Should().BeTrue("a valid v2 header with TLVs must not be dropped");
            (EndPoint? realEndPoint, int consumed, int bytesReceived) = await listener.Accepted.Task;
            consumed.Should().Be(316);
            bytesReceived.Should().BeGreaterThanOrEqualTo(316);
            realEndPoint.Should().Be(new IPEndPoint(IPAddress.Parse("203.0.113.7"), 40000));
        }
    }

    [Fact]
    public async Task OnProxyReadCompleted_V2HeaderLongerThanReadLimit_ClosesSocket()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using RecordingProxyTcpListener listener = new RecordingProxyTcpListener(protocol, hub, guard);

        (Socket client, Socket server) = await ConnectPairAsync();
        using (client)
        using (server)
        {
            // Only the 16-byte fixed part plus the addresses: the declared len (12 + 3 + 8192) exceeds the read limit,
            // so the listener must drop the connection without waiting for the rest.
            byte[] header = BuildV2Ipv4HeaderWithNoopTlv(noopValueLength: 8192);

            listener.BeginProxyHeaderRead(server);
            _ = await client.SendAsync(header.AsMemory(0, 28), SocketFlags.None);

            Task<int> closed = client.ReceiveAsync(new byte[1], SocketFlags.None);
            Task completed = await Task.WhenAny(listener.Accepted.Task, closed, Task.Delay(TimeSpan.FromSeconds(5)));

            completed.Should().BeSameAs(closed, "an oversized v2 header must close the socket");
            listener.Accepted.Task.IsCompleted.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("v2-bad-command")]
    [InlineData("v2-bad-family")]
    [InlineData("v1-bad-address")]
    [InlineData("not-a-proxy-header")]
    public async Task OnProxyReadCompleted_CompleteInvalidHeader_ClosesSocketWithoutWaitingForMoreBytes(string kind)
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using RecordingProxyTcpListener listener = new RecordingProxyTcpListener(protocol, hub, guard);

        byte[] header = BuildV2Ipv4HeaderWithNoopTlv(noopValueLength: 0);
        switch (kind)
        {
            case "v2-bad-command":
                header[12] = 0x22; // version 2, command 2 (undefined)
                break;
            case "v2-bad-family":
                header[13] = 0x41; // address family 4 (undefined), STREAM
                break;
            case "v1-bad-address":
                header = Encoding.ASCII.GetBytes("PROXY TCP4 203.0.113.256 198.51.100.1 40000 443\r\n");
                break;
            default:
                header = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: a\r\n\r\n");
                break;
        }

        (Socket client, Socket server) = await ConnectPairAsync();
        using (client)
        using (server)
        {
            // The listener is not activated, so no timeout sweep runs: only the header check itself can close the socket.
            listener.BeginProxyHeaderRead(server);
            _ = await client.SendAsync(header, SocketFlags.None);

            Task<int> closed = client.ReceiveAsync(new byte[1], SocketFlags.None);
            Task completed = await Task.WhenAny(listener.Accepted.Task, closed, Task.Delay(TimeSpan.FromSeconds(5)));

            completed.Should().BeSameAs(closed, "a complete header that cannot be parsed must be rejected at once");
            listener.Accepted.Task.IsCompleted.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("PROXY TCP4 0.0.0.0 198.51.100.1 40000 443\r\n")]
    [InlineData("PROXY TCP6 ::ffff:0.0.0.0 2001:db8::1 40000 443\r\n")]
    [InlineData("PROXY TCP6 :: 2001:db8::1 40000 443\r\n")]
    public async Task OnProxyReadCompleted_UnspecifiedSourceAddress_ClosesSocketInsteadOfAcceptingAsTheProxy(string line)
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        using ConnectionGuard guard = new(new ConnectionQuotaOptions());
        using RecordingProxyTcpListener listener = new RecordingProxyTcpListener(protocol, hub, guard);

        (Socket client, Socket server) = await ConnectPairAsync();
        using (client)
        using (server)
        {
            listener.BeginProxyHeaderRead(server);
            _ = await client.SendAsync(Encoding.ASCII.GetBytes(line), SocketFlags.None);

            Task<int> closed = client.ReceiveAsync(new byte[1], SocketFlags.None);
            Task completed = await Task.WhenAny(listener.Accepted.Task, closed, Task.Delay(TimeSpan.FromSeconds(5)));

            // 0.0.0.0 compares equal to the LOCAL marker, so it used to be accepted as the proxy's own connection.
            completed.Should().BeSameAs(closed, "an unspecified source address is not a client and must be rejected");
            listener.Accepted.Task.IsCompleted.Should().BeFalse();
        }
    }

    [Fact]
    public async Task OnProxyReadCompleted_ProxiedAddressRejectedByLimiter_RecordsLimiterRejection()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(false);
        using RecordingProxyTcpListener listener = new RecordingProxyTcpListener(protocol, hub, guard);

        (Socket client, Socket server) = await ConnectPairAsync();
        using (client)
        using (server)
        {
            byte[] header = BuildV2Ipv4HeaderWithNoopTlv(noopValueLength: 0);

            listener.BeginProxyHeaderRead(server);
            _ = await client.SendAsync(header, SocketFlags.None);

            Task<int> closed = client.ReceiveAsync(new byte[1], SocketFlags.None);
            Task completed = await Task.WhenAny(listener.Accepted.Task, closed, Task.Delay(TimeSpan.FromSeconds(5)));

            completed.Should().BeSameAs(closed, "a proxied address the limiter rejects must close the socket");
            listener.Accepted.Task.IsCompleted.Should().BeFalse();
            listener.Metrics.TotalLimiterRejections.Should().Be(1);
            listener.Metrics.TotalRejected.Should().Be(1);
        }
    }

    [Fact]
    public async Task OnProxyReadCompleted_WhenConnectionInitializationThrows_ClosesTheAcceptedSocket()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using ThrowingProxyTcpListener listener = new ThrowingProxyTcpListener(protocol, hub, guard);

        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        Task<Socket> acceptTask = Task.Run(() => acceptor.Accept());

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        using Socket server = await acceptTask;

        listener.BeginProxyHeaderRead(server);
        _ = await client.SendAsync(Encoding.ASCII.GetBytes("PROXY TCP4 203.0.113.7 198.51.100.1 40000 443\r\n"), SocketFlags.None);

        // A closed server socket surfaces as a zero-byte read on the client; an abandoned one just times out.
        byte[] buffer = new byte[1];
        Task<int> read = client.ReceiveAsync(buffer, SocketFlags.None);
        Task completed = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(5)));

        completed.Should().BeSameAs(read, "a failed initialization must close the accepted socket instead of leaking it");
    }

    [Fact]
    public async Task OnProxyReadCompleted_WhenSocketClosedBeforeLocalHeaderCompletes_ReleasesStateWithoutThrowing()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using ThrowingProxyTcpListener listener = new ThrowingProxyTcpListener(protocol, hub, guard);

        using Socket acceptor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        acceptor.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        acceptor.Listen(1);
        Task<Socket> acceptTask = Task.Run(() => acceptor.Accept());

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(acceptor.LocalEndPoint!);
        Socket server = await acceptTask;

        // A LOCAL-style (UNKNOWN) header carries no address, so the listener falls back to the socket's remote endpoint.
        _ = await client.SendAsync(Encoding.ASCII.GetBytes("PROXY UNKNOWN\r\n"), SocketFlags.None);

        // The sweep has already timed this handshake out (detached and closed it) while its read was completing.
        ProxyHeaderContext state = new()
        {
            Socket = server,
            Buffer = new byte[256],
            RemovedFromList = true,
        };

        using SocketAsyncEventArgs args = new();
        TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        args.Completed += (_, _) => received.TrySetResult();
        args.SetBuffer(state.Buffer, 0, 232);
        if (server.ReceiveAsync(args))
        {
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        args.SocketError.Should().Be(SocketError.Success);
        args.BytesTransferred.Should().BeGreaterThan(0);

        server.Close();
        args.UserToken = state;

        Action complete = () => listener.OnProxyReadCompleted(args);

        complete.Should().NotThrow("a completion callback that throws on an I/O thread crashes the process");
        args.UserToken.Should().BeNull("the handshake state and its receive args must be released");
        state.Buffer.Should().BeNull("the header buffer must be returned to the pool");
        guard.DidNotReceive().TryAccept(Arg.Any<IPEndPoint>());
    }
}
