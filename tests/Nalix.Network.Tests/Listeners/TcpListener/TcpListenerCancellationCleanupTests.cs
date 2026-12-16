// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Tasks;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Time;
using Nalix.Network.Listeners.Datagram;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class TcpListenerCancellationCleanupTests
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
    public void TcpListener_WhenDeactivatedWhileActivateIsBindingSocket_EndsStoppedAndCanBeReactivated()
    {
        ushort port = (ushort)TestPorts.Next();
        using ConnectionHub hub = new();
        using TestTcpListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());

        DeactivateOnBindObserver observer = new(listener);
        using (DiagnosticsEvents.Source.Subscribe(observer))
        {
            listener.Activate();
        }

        observer.Deactivated.Should().BeTrue("the test must stop the listener while Activate is still setting up its socket");
        listener.GetStateName().Should().Be("STOPPED", "a Deactivate that completed during startup must not be overwritten with RUNNING");

        listener.Activate();
        listener.GetStateName().Should().Be("RUNNING");
        listener.Deactivate();
    }

    [Fact]
    public void TcpListener_WhenDeactivatedWhileActivateIsBindingSocket_KeepsSharedTimingWheelActivationOfOtherListener()
    {
        NetworkSocketOptions socketOpts = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        bool originalEnableTimeout = socketOpts.EnableTimeout;
        socketOpts.EnableTimeout = true;

        try
        {
            TimingWheel wheel = InstanceManager.Instance.GetOrCreateInstance<TimingWheel>();
            using ConnectionHub hub = new();
            using TestTcpListener running = new((ushort)TestPorts.Next(), CreateProtocol(), hub, CreateAcceptingGuard());
            using TestTcpListener stopped = new((ushort)TestPorts.Next(), CreateProtocol(), hub, CreateAcceptingGuard());

            running.Activate();
            running.GetStateName().Should().Be("RUNNING");
            int activationsWithRunningListener = ReadWheelActivations(wheel);

            DeactivateOnBindObserver observer = new(stopped);
            using (DiagnosticsEvents.Source.Subscribe(observer))
            {
                stopped.Activate();
            }

            observer.Deactivated.Should().BeTrue("the test must stop the listener while Activate is still setting up its socket");
            stopped.GetStateName().Should().Be("STOPPED");
            ReadWheelActivations(wheel).Should().Be(activationsWithRunningListener,
                "a listener stopped during startup must not take back the shared wheel activation of a listener that is still running");

            running.Deactivate();
            ReadWheelActivations(wheel).Should().Be(activationsWithRunningListener - 1);
        }
        finally
        {
            socketOpts.EnableTimeout = originalEnableTimeout;
        }
    }

    [Fact]
    public void TcpListener_WhenActivateFailsAfterBindingSocket_ReleasesSocketAndSharedTimingWheel()
    {
        using ConfigurationOptionsScope<ProxyProtocolOptions> proxyScope = new();
        using ConfigurationOptionsScope<NetworkSocketOptions> socketScope = new();
        proxyScope.Options.Enabled = true;
        proxyScope.Options.RequireTrustedProxy = true;
        socketScope.Options.EnableTimeout = true;

        ushort port = (ushort)TestPorts.Next();
        TimingWheel wheel = InstanceManager.Instance.GetOrCreateInstance<TimingWheel>();
        int activationsBefore = ReadWheelActivations(wheel);

        // Another job already holds the name of the proxy header sweep, so startup fails after the socket is bound.
        using IRecurringHandle blocker = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
            $"{TaskNaming.Tags.Tcp}.{TaskNaming.Tags.Proxy}.Sweep.{port}", TimeSpan.FromHours(1), _ => ValueTask.CompletedTask);

        using ConnectionHub hub = new();
        using TestTcpListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());

        Action activate = () => listener.Activate();
        _ = activate.Should().Throw<InternalErrorException>();

        listener.GetStateName().Should().Be("STOPPED");
        ReadWheelActivations(wheel).Should().Be(activationsBefore, "a failed start must give back its shared wheel activation");

        using Socket probe = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Action connect = () => probe.Connect(IPAddress.Loopback, port);
        connect.Should().Throw<SocketException>("a failed start must not leave the port listening with no accept loop")
            .Which.SocketErrorCode.Should().Be(SocketError.ConnectionRefused);
    }

    [Fact]
    public void TcpListener_WhenPortIsTaken_ThrowsAndCanBeActivatedOnceThePortIsFree()
    {
        ushort port = (ushort)TestPorts.Next();
        using ConnectionHub hub = new();
        using TestTcpListener listener = new(port, CreateProtocol(), hub, CreateAcceptingGuard());

        using (Socket occupant = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            occupant.Bind(new IPEndPoint(IPAddress.Any, port));
            occupant.Listen(1);

            Action activate = () => listener.Activate();
            _ = activate.Should().Throw<SocketException>();
            listener.GetStateName().Should().Be("STOPPED");
        }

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

    /// <summary>Calls <c>Deactivate</c> from the listener's own "about to bind" diagnostic, while it is still STARTING.</summary>
    private sealed class DeactivateOnBindObserver(TestTcpListener listener) : IObserver<KeyValuePair<string, object?>>
    {
        private int _deactivated;

        public bool Deactivated => Volatile.Read(ref _deactivated) != 0;

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog { Tag: "NW.TcpListenerBase:Initialize" } log
                && log.Message.StartsWith("config-bind", StringComparison.Ordinal)
                && listener.GetStateName() == "STARTING"
                && Interlocked.Exchange(ref _deactivated, 1) == 0)
            {
                listener.Deactivate();
            }
        }
    }

    private static int ReadWheelActivations(TimingWheel wheel)
        => (int)typeof(TimingWheel).GetField("_activeListeners", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(wheel)!;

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
