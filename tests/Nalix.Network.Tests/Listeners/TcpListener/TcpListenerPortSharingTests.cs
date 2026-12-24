// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

[Collection(TestCollections.NetworkConfig)]
public sealed class TcpListenerPortSharingTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private sealed class TestTcpListener(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : TcpListenerBase(port, protocol, hub, guard);

    [Fact]
    public async Task Activate_WhenAnotherListenerOwnsThePort_ThrowsInsteadOfSharingIt()
    {
        using ConfigurationOptionsScope<NetworkSocketOptions> scope = new();
        NetworkSocketOptions defaults = new();
        scope.Options.ReuseAddress = defaults.ReuseAddress;
        scope.Options.ReusePort = defaults.ReusePort;

        using ConnectionHub hub = new();
        ushort port = (ushort)TestPorts.Next();
        TaskCompletionSource accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TestTcpListener first = new(port, CreateProtocol(accepted), hub, CreateAcceptingGuard());
        first.Activate();

        using TestTcpListener second = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        SocketException error = Assert.Throws<SocketException>(() => second.Activate());

        Assert.Equal(SocketError.AddressAlreadyInUse, error.SocketErrorCode);

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(s_timeout);
        await accepted.Task.WaitAsync(s_timeout);

        // With the first listener stopped, nothing may be left listening on the port: the second one is not.
        first.Deactivate();
        using Socket late = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _ = await Assert.ThrowsAnyAsync<SocketException>(() => late.ConnectAsync(IPAddress.Loopback, port).WaitAsync(s_timeout));
    }

    [Fact]
    public void Activate_WhenReusePortIsEnabled_SharesThePort()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using ConfigurationOptionsScope<NetworkSocketOptions> scope = new();
        scope.Options.ReusePort = true;
        scope.Options.ReuseAddress = false;

        using ConnectionHub hub = new();
        ushort port = (ushort)TestPorts.Next();
        using TestTcpListener first = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        first.Activate();

        using TestTcpListener second = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        second.Activate();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Activate_AfterServerSideCloseOfAnAcceptedConnection_RebindsThePort(bool reuseAddress)
    {
        using ConfigurationOptionsScope<NetworkSocketOptions> scope = new();
        scope.Options.ReuseAddress = reuseAddress;
        scope.Options.ReusePort = false;

        // The Windows listener binds exclusively whatever the options say; this covers the Unix bind.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using ConnectionHub hub = new();
        ushort port = (ushort)TestPorts.Next();
        TaskCompletionSource<IConnection> accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IProtocol protocol = CreateProtocol();
        protocol.When(p => p.OnAccept(Arg.Any<IConnection>(), Arg.Any<CancellationToken>()))
                .Do(call => accepted.TrySetResult(call.Arg<IConnection>()));

        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using (TestTcpListener first = new(port, protocol, hub, CreateAcceptingGuard()))
        {
            first.Activate();
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(s_timeout);
            IConnection connection = await accepted.Task.WaitAsync(s_timeout);

            // The server closes first, so its side of the connection is the one left in TIME_WAIT.
            connection.Disconnect();
            Assert.Equal(0, await client.ReceiveAsync(new byte[1]).WaitAsync(s_timeout));
            client.Close();
            first.Deactivate();
        }

        // The port must really be held by TIME_WAIT, otherwise the rebind below proves nothing.
        Assert.True(SpinWait.SpinUntil(() => HasTimeWait(port), s_timeout));

        using TestTcpListener second = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        second.Activate();

        using Socket next = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await next.ConnectAsync(IPAddress.Loopback, port).WaitAsync(s_timeout);
    }

    private static bool HasTimeWait(int port) =>
        Array.Exists(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections(),
            c => c.LocalEndPoint.Port == port && c.State == TcpState.TimeWait);

    private static IProtocol CreateProtocol(TaskCompletionSource? accepted = null)
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        _ = protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        _ = protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        if (accepted is not null)
        {
            protocol.When(p => p.OnAccept(Arg.Any<IConnection>(), Arg.Any<CancellationToken>()))
                    .Do(_ => accepted.TrySetResult());
        }

        return protocol;
    }

    private static IConnectionGuard CreateAcceptingGuard()
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        _ = guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        return guard;
    }
}
