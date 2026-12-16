// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Tasks;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketListenerActivateTests
{
    private sealed class TestWebSocketListener(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(port, "/ws/", protocol, hub, guard);

    [Fact]
    public async Task Activate_WhenSweepJobCannotBeScheduled_ThrowsAndStopsListening()
    {
        NetworkWebSocketOptions wsOpts = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string originalHost = wsOpts.Host;
        wsOpts.Host = "127.0.0.1";

        ushort port = (ushort)TestPorts.Next();
        TaskManager tasks = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();

        // Taking the sweep job's name first makes ScheduleRecurring fail after the socket is already listening.
        string sweepName = $"{TaskNaming.Tags.WebSocket}.{TaskNaming.Tags.Service}.{port}";
        _ = tasks.ScheduleRecurring(sweepName, TimeSpan.FromHours(1), _ => ValueTask.CompletedTask);

        try
        {
            using ConnectionHub hub = new();
            using TestWebSocketListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());

            Action activate = () => listener.Activate();
            _ = activate.Should().Throw<InternalErrorException>();

            using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Func<Task> connect = () => client.ConnectAsync(IPAddress.Loopback, port);
            _ = await connect.Should().ThrowAsync<SocketException>("a failed Activate must not leave the port listening");

            // The listener is back in the stopped state, so it can be activated once the name is free.
            tasks.CancelRecurring(sweepName);
            listener.Activate();

            using Socket second = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await second.ConnectAsync(IPAddress.Loopback, port);
            second.Connected.Should().BeTrue();

            listener.Deactivate();
        }
        finally
        {
            tasks.CancelRecurring(sweepName);
            wsOpts.Host = originalHost;
        }
    }

    [Fact]
    public void Activate_WhenPortIsTaken_ThrowsAndFreesSweepJobName()
    {
        NetworkWebSocketOptions wsOpts = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string originalHost = wsOpts.Host;
        wsOpts.Host = "127.0.0.1";

        ushort port = (ushort)TestPorts.Next();
        TaskManager tasks = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();
        string sweepName = $"{TaskNaming.Tags.WebSocket}.{TaskNaming.Tags.Service}.{port}";

        try
        {
            using Socket blocker = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            blocker.Bind(new IPEndPoint(IPAddress.Loopback, port));
            blocker.Listen(1);

            using ConnectionHub hub = new();
            using TestWebSocketListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());

            Action activate = () => listener.Activate();
            _ = activate.Should().Throw<SocketException>();

            // The sweep scheduled for the failed activation must not keep its name.
            Action schedule = () => tasks.ScheduleRecurring(sweepName, TimeSpan.FromHours(1), _ => ValueTask.CompletedTask);
            _ = schedule.Should().NotThrow();
        }
        finally
        {
            tasks.CancelRecurring(sweepName);
            wsOpts.Host = originalHost;
        }
    }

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
