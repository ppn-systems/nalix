// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Hosting;
using Nalix.Hosting.Internal;
using Nalix.Hosting.Options;
using Nalix.Hosting.Tests.TestSupport;
using Nalix.Network.Connections;
using Nalix.Runtime.Dispatching;
using NSubstitute;
using Nalix.Tests.Shared;

namespace Nalix.Hosting.Tests;

[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationShutdownTests : IDisposable
{
    private sealed class DisposablePacketDispatch : IPacketDispatch, IDisposable
    {
        public int DisposeCalls;
        public bool ThrowOnDeactivate;
        public bool ThrowOnActivate;
        public void Activate(CancellationToken cancellationToken = default)
        {
            if (this.ThrowOnActivate)
            {
                throw new InvalidOperationException("dispatch activate failure");
            }
        }
        public void Deactivate(CancellationToken cancellationToken = default)
        {
            if (this.ThrowOnDeactivate)
            {
                throw new InvalidOperationException("dispatch deactivate failure");
            }
        }
        public void HandlePacket(IBufferLease lease, IConnection connection) { }
        public string GenerateReport() => string.Empty;
        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer) { }
        public void Dispose() => Interlocked.Increment(ref this.DisposeCalls);
    }

    // Connection's type initializer needs the shared pool manager, whichever test here runs first.
    public NetworkApplicationShutdownTests() => EnsurePoolConfigured();

    private static void EnsurePoolConfigured()
    {
        try
        {
            ObjectPoolManager poolManager = new(new ObjectPoolOptions { EnableDiagnostics = false });
            ObjectPoolManager.Configure(poolManager);
            InstanceManager.Instance.Register<IObjectPoolManager>(poolManager);
            InstanceManager.Instance.Register<ObjectPoolManager>(poolManager);
        }
        catch (InvalidOperationException)
        {
            // Another test already configured the shared pool manager.
        }
    }

    [Fact]
    public async Task Deactivate_WhenCalled_DisposesPacketDispatch()
    {
        DisposablePacketDispatch dispatch = new();
        using NetworkApplication app = new(
            NullLogger.Instance,
            static () => { },
            () => dispatch,
            []);

        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        dispatch.DisposeCalls.Should().Be(1, "_packetDispatch must be disposed during DeactivateAsync");
    }

    [Fact]
    public async Task DeactivateAsync_WhenPacketDispatchDeactivateThrows_StillDisposesPacketDispatch()
    {
        DisposablePacketDispatch dispatch = new() { ThrowOnDeactivate = true };
        using NetworkApplication app = new(
            NullLogger.Instance,
            static () => { },
            () => dispatch,
            []);

        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        dispatch.DisposeCalls.Should().Be(1, "a failed Deactivate must not skip disposing the packet dispatch");
    }

    [Fact]
    public async Task DeactivateAsync_WhenListenerDeactivateThrows_StillDisposesListener()
    {
        IListener listener = Substitute.For<IListener>();
        listener.When(x => x.Deactivate(Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("listener deactivate failure"));

        using NetworkApplication app = new(
            NullLogger.Instance,
            static () => { },
            () => new DisposablePacketDispatch(),
            [_ => new ListenerBinding(listener, null, null, null)]);

        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        listener.Received(1).Dispose();
    }

    [Fact]
    public async Task Deactivate_WithActiveHubConnections_DisconnectsDuringGracefulDrain()
    {
        ConnectionHub hub = new();
        InstanceManager.Instance.Register<IConnectionHub>(hub);

        IConnection conn = Substitute.For<IConnection>();
        conn.ConnectionId.Returns(777UL);
        conn.NetworkEndpoint.Returns(Substitute.For<INetworkEndpoint>());
        hub.RegisterConnection(conn);

        using NetworkApplication app = new(
            NullLogger.Instance,
            static () => { },
            () => new DisposablePacketDispatch(),
            []);

        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        conn.Received(1).Disconnect(Arg.Any<string?>());
    }

    [Fact]
    public async Task DeactivateAsync_WhenWorkerGroupStuck_CompletesWithinBoundedShutdownTimeout()
    {
        HostingOptions hostingOpts = ConfigurationManager.Instance.Get<HostingOptions>();
        int origTimeout = hostingOpts.ShutdownTimeoutMs;
        hostingOpts.ShutdownTimeoutMs = 200;

        using CancellationTokenSource releaseWorker = new();
        IWorkerHandle? stuckWorker = null;

        try
        {
            TaskManager tm = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();
            stuckWorker = tm.ScheduleWorker(
                name: $"stuck.shutdown.{Guid.NewGuid():N}",
                group: "net/stuck-test",
                work: async (ctx, ct) =>
                {
                    // Intentionally ignore worker cancellation until test cleanup
                    try { await Task.Delay(30_000, releaseWorker.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                },
                options: new WorkerOptions
                {
                    IdType = SnowflakeType.System,
                    RetainFor = TimeSpan.Zero,
                });

            SpinWait.SpinUntil(() => stuckWorker.IsRunning, 2_000);

            using NetworkApplication app = new(
                NullLogger.Instance,
                static () => { },
                () => new DisposablePacketDispatch(),
                []);

            await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

            Task deactivate = app.DeactivateAsync();
            Task completed = await Task.WhenAny(deactivate, Task.Delay(TimeSpan.FromSeconds(3)));

            completed.Should().BeSameAs(deactivate,
                "DeactivateAsync must bound WaitGroupAsync with ShutdownTimeoutMs instead of hanging on a stuck worker");
            await deactivate;
        }
        finally
        {
            hostingOpts.ShutdownTimeoutMs = origTimeout;
            releaseWorker.Cancel();
            stuckWorker?.Dispose();
        }
    }

    [Fact]
    public async Task ActivateAsync_WhenListenerThrows_DisposesPacketDispatchViaCleanupPartialActivation()
    {
        DisposablePacketDispatch dispatch = new();
        IListener failingListener = Substitute.For<IListener>();
        failingListener.When(x => x.Activate(Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("listener activate failure"));

        using NetworkApplication app = new(
            NullLogger.Instance,
            static () => { },
            () => dispatch,
            [_ => new ListenerBinding(failingListener, null, null, null)]);

        Func<Task> act = () => app.ActivateAsync();
        _ = await act.Should().ThrowAsync<InvalidOperationException>();

        dispatch.DisposeCalls.Should().Be(1, "CleanupPartialActivation must dispose _packetDispatch");
    }

    [Fact]
    public async Task ActivateAsync_WhenPacketDispatchActivateThrows_DisposesDispatchAndSkipsListeners()
    {
        DisposablePacketDispatch dispatch = new() { ThrowOnActivate = true };
        int listenerFactoryCalls = 0;

        NetworkApplication app = new(
            NullLogger.Instance,
            static () => { },
            () => dispatch,
            [_ =>
            {
                listenerFactoryCalls++;
                return new ListenerBinding(Substitute.For<IListener>(), null, null, null);
            }]);

        Func<Task> act = () => app.ActivateAsync();
        _ = await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("dispatch activate failure");

        // The application never started, so disposing it does not reach the dispatch: the failed start must.
        await app.DisposeAsync();

        dispatch.DisposeCalls.Should().Be(1, "a dispatch whose Activate throws must be disposed by the failed start");
        listenerFactoryCalls.Should().Be(0, "no listener may be created for a dispatch that failed to start");
    }

    [Fact]
    public async Task Deactivate_WithZeroShutdownTimeoutAndThrowingDisconnect_CompletesCleanly()
    {
        HostingOptions hostingOpts = ConfigurationManager.Instance.Get<HostingOptions>();
        int origTimeout = hostingOpts.ShutdownTimeoutMs;
        int origDrain = hostingOpts.GracefulDrainTimeoutMs;
        hostingOpts.ShutdownTimeoutMs = 0;
        hostingOpts.GracefulDrainTimeoutMs = 0;

        try
        {
            ConnectionHub hub = new();
            InstanceManager.Instance.Register<IConnectionHub>(hub);

            IConnection conn = Substitute.For<IConnection>();
            conn.ConnectionId.Returns(888UL);
            conn.NetworkEndpoint.Returns(Substitute.For<INetworkEndpoint>());
            conn.When(x => x.Disconnect(Arg.Any<string?>()))
                .Do(_ => throw new InvalidOperationException("disconnect error"));
            hub.RegisterConnection(conn);

            using NetworkApplication app = new(
                NullLogger.Instance,
                static () => { },
                () => new DisposablePacketDispatch(),
                []);

            await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

            conn.Received(1).Disconnect(Arg.Any<string?>());
        }
        finally
        {
            hostingOpts.ShutdownTimeoutMs = origTimeout;
            hostingOpts.GracefulDrainTimeoutMs = origDrain;
        }
    }

    [Fact]
    public async Task DeactivateAsync_WhenRealConnectionHasPendingPackets_PollsUntilDrainedThenDisconnects()
    {
        HostingOptions hostingOpts = ConfigurationManager.Instance.Get<HostingOptions>();
        int origDrain = hostingOpts.GracefulDrainTimeoutMs;
        hostingOpts.GracefulDrainTimeoutMs = 2_000;

        try
        {
            ConnectionHub hub = new();
            InstanceManager.Instance.Register<IConnectionHub>(hub);

            using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect((IPEndPoint)listener.LocalEndPoint!);
            using Socket server = listener.Accept();

            IOpCodeExtractor extractor = Substitute.For<IOpCodeExtractor>();
            using Connection conn = new(server, extractor);
            hub.RegisterConnection(conn);

            ManualResetEventSlim entered = new(false);
            ManualResetEventSlim release = new(false);
            conn.MessageProcessing += (_, _) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            };
            conn.Transport.UseFraming(TransportFraming.UInt16LengthPrefixed);
            conn.Transport.BeginReceive();

            await client.SendAsync(new byte[] { 10, 0, 1, 2, 3, 4, 5, 6, 7, 8 }, SocketFlags.None);
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            conn.PendingPackets.Should().BeGreaterThan(0);

            using NetworkApplication app = new(
                NullLogger.Instance,
                static () => { },
                () => new DisposablePacketDispatch(),
                []);
            await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

            Task deactivateTask = app.DeactivateAsync();
            await Task.Delay(60);
            deactivateTask.IsCompleted.Should().BeFalse("DeactivateAsync must wait while PendingPackets > 0");

            release.Set();
            await deactivateTask.WaitAsync(TestUtils.Timeout);
            conn.IsDisposed.Should().BeTrue();
        }
        finally
        {
            hostingOpts.GracefulDrainTimeoutMs = origDrain;
        }
    }

    [Fact]
    public async Task DeactivateAsync_WhenCustomConnectionReportsPendingPackets_WaitsUntilDrainedThenDisconnects()
    {
        HostingOptions hostingOpts = ConfigurationManager.Instance.Get<HostingOptions>();
        int origDrain = hostingOpts.GracefulDrainTimeoutMs;
        hostingOpts.GracefulDrainTimeoutMs = 10_000;

        try
        {
            // A connection type the host does not know, which only declares the capability.
            IConnection conn = Substitute.For<IConnection, IConnectionPendingPackets>();
            int reads = 0;
            int readsAtDisconnect = -1;
            ((IConnectionPendingPackets)conn).PendingPackets.Returns(_ => Interlocked.Increment(ref reads) < 3 ? 1 : 0);
            conn.When(x => x.Disconnect(Arg.Any<string?>())).Do(_ => readsAtDisconnect = Volatile.Read(ref reads));

            IConnectionHub hub = Substitute.For<IConnectionHub>();
            hub.Count.Returns(1);
            hub.ListConnections().Returns([conn]);
            InstanceManager.Instance.Register<IConnectionHub>(hub);

            using NetworkApplication app = new(
                NullLogger.Instance,
                static () => { },
                () => new DisposablePacketDispatch(),
                []);
            await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

            readsAtDisconnect.Should().Be(3, "the connection may only be closed once it reports nothing pending");
        }
        finally
        {
            hostingOpts.GracefulDrainTimeoutMs = origDrain;
        }
    }

    [Fact]
    public async Task DeactivateAsync_WhenTokenCanceledDuringDrain_StillShutsDownAndCanActivateAgain()
    {
        HostingOptions hostingOpts = ConfigurationManager.Instance.Get<HostingOptions>();
        int origDrain = hostingOpts.GracefulDrainTimeoutMs;
        hostingOpts.GracefulDrainTimeoutMs = 2_000;

        ManualResetEventSlim release = new(false);

        try
        {
            using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect((IPEndPoint)listener.LocalEndPoint!);
            using Socket server = listener.Accept();

            IOpCodeExtractor extractor = Substitute.For<IOpCodeExtractor>();
            using Connection conn = new(server, extractor);

            ManualResetEventSlim entered = new(false);
            conn.MessageProcessing += (_, _) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            };
            conn.Transport.UseFraming(TransportFraming.UInt16LengthPrefixed);
            conn.Transport.BeginReceive();

            await client.SendAsync(new byte[] { 10, 0, 1, 2, 3, 4, 5, 6, 7, 8 }, SocketFlags.None);
            entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
            conn.PendingPackets.Should().BeGreaterThan(0);

            // The first listing is the drain loop's pending check: cancel the shutdown token there so the
            // drain is waiting on in-flight work when cancellation arrives. Later listings release the work.
            using CancellationTokenSource shutdownCts = new();
            int listings = 0;
            IConnectionHub hub = Substitute.For<IConnectionHub>();
            hub.Count.Returns(1);
            hub.ListConnections().Returns(_ =>
            {
                if (Interlocked.Increment(ref listings) == 1)
                {
                    shutdownCts.Cancel();
                }
                else
                {
                    release.Set();
                }

                return new IConnection[] { conn };
            });
            InstanceManager.Instance.Register<IConnectionHub>(hub);

            int dispatchCreations = 0;
            DisposablePacketDispatch dispatch = new();
            using NetworkApplication app = new(
                NullLogger.Instance,
                static () => { },
                () => Interlocked.Increment(ref dispatchCreations) == 1 ? dispatch : new DisposablePacketDispatch(),
                []);
            await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

            Func<Task> deactivate = () => app.DeactivateAsync(shutdownCts.Token).WaitAsync(TestUtils.Timeout);
            _ = await deactivate.Should().NotThrowAsync("canceling the token only cuts the drain wait short");

            conn.IsDisposed.Should().BeTrue("connections are still closed when the drain wait is canceled");
            dispatch.DisposeCalls.Should().Be(1, "the packet dispatch is still disposed when the drain wait is canceled");

            await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
            dispatchCreations.Should().Be(2, "the application must be stopped so a later ActivateAsync starts it again");
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
        finally
        {
            release.Set();
            release.Dispose();
            hostingOpts.GracefulDrainTimeoutMs = origDrain;
        }
    }

    public void Dispose() => TestInstances.Clear();
}
