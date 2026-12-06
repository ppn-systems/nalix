// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Datagram;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class ListenerCancellationCleanupTests
{
    private sealed class TestTcpListener(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : TcpListenerBase(port, protocol, hub, guard)
    {
        public string GetStateName()
        {
            using MemoryStream ms = new();
            using (Utf8JsonWriter w = new(ms))
            {
                this.WriteReportData(w);
            }

            using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
            return doc.RootElement.GetProperty("State").GetString() ?? string.Empty;
        }
    }

    private sealed class TestWebSocketListener(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(port, "/ws/", protocol, hub, guard)
    {
        public string GetStateName()
        {
            using MemoryStream ms = new();
            using (Utf8JsonWriter w = new(ms))
            {
                this.WriteReportData(w);
            }

            using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
            return doc.RootElement.GetProperty("State").GetString() ?? string.Empty;
        }
    }

    [Fact]
    public void TcpListener_WhenActivateTokenCancelled_RunsFullCleanupAndAllowsReactivation()
    {
        ushort port = (ushort)TestPorts.Next();
        using ConnectionHub hub = new();
        using TestTcpListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());

        using CancellationTokenSource cts = new();
        listener.Activate(cts.Token);
        listener.GetStateName().Should().Be("RUNNING");

        cts.Cancel();

        bool stopped = SpinWait.SpinUntil(() => listener.GetStateName() == "STOPPED", 5_000);
        stopped.Should().BeTrue("cancelling Activate(ct) must complete full TcpListenerBase cleanup to STOPPED");

        listener.Activate();
        listener.GetStateName().Should().Be("RUNNING");
        listener.Deactivate();
    }

    [Fact]
    public void WebSocketListener_WhenActivateTokenCancelled_CleansUpRecurringSweeperAndAllowsReactivation()
    {
        ushort port = (ushort)TestPorts.Next();
        NetworkWebSocketOptions wsOpts = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string originalHost = wsOpts.Host;
        wsOpts.Host = "127.0.0.1";

        try
        {
            using ConnectionHub hub = new();
            using TestWebSocketListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());

            using CancellationTokenSource cts = new();
            listener.Activate(cts.Token);
            listener.GetStateName().Should().Be("RUNNING");

            cts.Cancel();

            bool stopped = SpinWait.SpinUntil(() => listener.GetStateName() == "STOPPED", 5_000);
            stopped.Should().BeTrue("cancelling Activate(ct) must invoke WebSocketListenerBase.Deactivate");

            // If _recurringHandle was NOT cleaned up on cancellation, re-activating throws duplicate recurring task name.
            Action reactivate = () => listener.Activate();
            reactivate.Should().NotThrow("Deactivate must cancel the recurring handshake sweeper handle when Activate(ct) is cancelled");
            listener.Deactivate();
        }
        finally
        {
            wsOpts.Host = originalHost;
        }
    }

    [Fact]
    public void DatagramListener_WhenActivateTokenCancelled_RunsCleanupAndReleasesSocket()
    {
        using DatagramListener listener = new(
            0, CreateProtocol(), Substitute.For<IConnectionHub>(), Substitute.For<IDatagramProtectionFactory>());

        using CancellationTokenSource cts = new();
        listener.Activate(cts.Token);
        ushort port = listener.Port;
        listener.IsListening.Should().BeTrue();

        cts.Cancel();

        bool stopped = SpinWait.SpinUntil(() =>
        {
            if (listener.IsListening)
            {
                return false;
            }

            if (GetDatagramStateName(listener) == "STOPPED")
            {
                return true;
            }

            Thread.Sleep(10);
            return false;
        }, 5_000);
        stopped.Should().BeTrue("cancelling Activate(ct) must run DatagramListener.Deactivate cleanup to STOPPED");
        listener.IsListening.Should().BeFalse();

        // Verify socket was released by binding a new listener on the same port.
        using DatagramListener replacement = new(
            port, CreateProtocol(), Substitute.For<IConnectionHub>(), Substitute.For<IDatagramProtectionFactory>());
        replacement.Activate();
        replacement.IsListening.Should().BeTrue();
        replacement.Deactivate();
    }

    private static string GetDatagramStateName(DatagramListener listener)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms))
        {
            listener.WriteReportData(w);
        }

        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.GetProperty("State").GetString() ?? string.Empty;
    }

    private static IProtocol CreateProtocol()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        return protocol;
    }

    private static IConnectionGuard CreateAcceptingGuard()
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<System.Net.IPEndPoint>()).Returns(true);
        return guard;
    }
}
