// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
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

    [Fact]
    public async Task OnProxyReadCompleted_WhenConnectionInitializationThrows_ClosesTheAcceptedSocket()
    {
        var protocol = Substitute.For<IProtocol>();
        var hub = Substitute.For<IConnectionHub>();
        var guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using var listener = new ThrowingProxyTcpListener(protocol, hub, guard);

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
        var protocol = Substitute.For<IProtocol>();
        var hub = Substitute.For<IConnectionHub>();
        var guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        using var listener = new ThrowingProxyTcpListener(protocol, hub, guard);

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
