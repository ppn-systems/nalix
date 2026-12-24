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
using Nalix.Framework.Injection;
using Nalix.Framework.Tasks;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerPortSharingTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private sealed class TestWebSocketListener(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(port, "/ws/", protocol, hub, guard);

    [Fact]
    public async Task Activate_WhenAnotherListenerOwnsThePort_ThrowsInsteadOfSharingIt()
    {
        using ConfigurationOptionsScope<NetworkSocketOptions> scope = new();
        NetworkSocketOptions defaults = new();
        scope.Options.ReuseAddress = defaults.ReuseAddress;
        scope.Options.ReusePort = defaults.ReusePort;

        using ConnectionHub hub = new();
        ushort port = (ushort)TestPorts.Next();
        using TestWebSocketListener first = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        first.Activate();
        ReleaseSweepJobName(port);

        using TestWebSocketListener second = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        SocketException error = Assert.Throws<SocketException>(() => second.Activate());

        Assert.Equal(SocketError.AddressAlreadyInUse, error.SocketErrorCode);

        using ClientWebSocket client = new();
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws/"), CancellationToken.None).WaitAsync(s_timeout);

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
        using TestWebSocketListener first = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        first.Activate();
        ReleaseSweepJobName(port);

        using TestWebSocketListener second = new(port, CreateProtocol(), hub, CreateAcceptingGuard());
        second.Activate();
    }

    // Two listeners of one process on one port collide on the sweep job name before the second one reaches its
    // socket. Releasing the name stands in for the second listener living in another process.
    private static void ReleaseSweepJobName(ushort port) =>
        InstanceManager.Instance.GetOrCreateInstance<TaskManager>()
                                .CancelRecurring($"{TaskNaming.Tags.WebSocket}.{TaskNaming.Tags.Service}.{port}");

    private static IProtocol CreateProtocol()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        _ = protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        _ = protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        return protocol;
    }

    private static IConnectionGuard CreateAcceptingGuard()
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        _ = guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
        return guard;
    }
}
