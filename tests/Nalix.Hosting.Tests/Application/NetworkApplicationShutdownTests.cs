// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Hosting;
using Nalix.Hosting.Internal;
using Nalix.Hosting.Options;
using Nalix.Hosting.Tests.TestSupport;
using Nalix.Network.Connections;
using Nalix.Runtime.Dispatching;
using NSubstitute;

namespace Nalix.Hosting.Tests.Application;

[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationShutdownTests : IDisposable
{
    private sealed class DisposablePacketDispatch : IPacketDispatch, IDisposable
    {
        public int DisposeCalls;
        public void Activate(CancellationToken cancellationToken = default) { }
        public void Deactivate(CancellationToken cancellationToken = default) { }
        public void HandlePacket(IBufferLease lease, IConnection connection) { }
        public string GenerateReport() => string.Empty;
        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer) { }
        public void Dispose() => Interlocked.Increment(ref this.DisposeCalls);
    }

    [Fact]
    public async Task DeactivateAsync_DisposesPacketDispatch()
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
    public async Task DeactivateAsync_DisconnectsActiveHubConnectionsDuringGracefulDrain()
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

    public void Dispose() => InstanceManager.Instance.Clear(dispose: false);
}
