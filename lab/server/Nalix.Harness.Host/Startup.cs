// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Harness.Host.Application;
using Nalix.Harness.Host.Configuration;
using Nalix.Harness.Host.Domain;
using Nalix.Harness.Host.Handlers;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Nalix.Observability;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Throttling;

namespace Nalix.Harness.Host;

internal sealed class HostRuntime : IAsyncDisposable
{
    public required NetworkApplication Application { get; init; }

    public required ConnectionHub ConnectionHub { get; init; }

    public required GroupMembershipObserver GroupObserver { get; init; }

    public async ValueTask DisposeAsync()
    {
        await this.Application.DisposeAsync().ConfigureAwait(false);
        this.GroupObserver.Dispose();
        this.ConnectionHub.Dispose();
    }
}

/// <summary>
/// Builds the dual-transport (TCP + WebSocket) Nalix host with Observability and all harness workloads.
/// </summary>
internal static class Startup
{
    internal static HostRuntime BuildHost(
        HostOptions options,
        ServerConfigStore configStore,
        ILogger logger,
        HarnessStateStore stateStore,
        HostSupervisorSignal supervisor)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configStore);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(supervisor);

        ushort tcpPort = ServerConfigStore.CurrentTcpPort;
        NetworkWebSocketOptions wsOpts = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string wsPath = string.IsNullOrWhiteSpace(wsOpts.Path) ? HostOptions.DefaultWebSocketPath : wsOpts.Path;

        ConnectionHub connectionHub = new();
        InMemoryGroupStore groupStore = new();
        GroupMembershipObserver groupObserver = new(connectionHub, groupStore);

        INetworkApplicationBuilder builder = NetworkApplication.CreateBuilder()
            .UseLogger(logger)
            .UseConnectionHub(connectionHub)
            .UseSessions()
            .UseGroups()
            .UseTimeSync()
            .UseSystemControl()
            .UseSecureConnections(options.CertificatePath)
            .UseObservability(obs =>
            {
                obs.PrivateKeyPath = options.ObservabilityKeyPath;
                obs.HistoryEnabled = options.ObservabilityHistoryEnabled;
            })
            .ConfigureDispatchOptions(dispatch =>
            {
                TokenBucketLimiter bucket = new();
                InstanceManager.Instance.Register(bucket);
                PolicyRateLimiter policy = new();
                InstanceManager.Instance.Register(policy);

                _ = dispatch.WithMiddleware(new PermissionMiddleware())
                            .WithMiddleware(new RateLimitMiddleware(policy, bucket))
                            .WithMiddleware(new TimeoutMiddleware());
            })
            .MapHandlers<WireHandlers>()
            .MapHandlers<EchoHandlers>()
            .MapHandlers<BurstHandlers>()
            .MapHandlers(() => new HarnessSessionHandlers(stateStore))
            .MapHandlers(() => new GroupHandlers(connectionHub, groupStore))
            .MapHandlers(() => new ControlHandlers(configStore, connectionHub, stateStore, supervisor));

        _ = builder.MapTcp<DefaultProtocol>()
            .OnPort(tcpPort)
            .Bind();

        _ = builder.MapWebSocket<DefaultProtocol>()
            .OnPort(wsOpts.Port)
            .WithPath(wsPath)
            .Bind();

#pragma warning disable NALIX040 // Default BufferPoolManager is intentional for baseline harness measurements.
#pragma warning disable NALIX041 // ConnectionHub is passed via UseConnectionHub(connectionHub) above.
        return new HostRuntime
        {
            Application = builder.Build(),
            ConnectionHub = connectionHub,
            GroupObserver = groupObserver
        };
#pragma warning restore NALIX041
#pragma warning restore NALIX040
    }

    internal static string GetServerPublicKeyHex()
        => Convert.ToHexStringLower(HandshakeHandlers.ServerPublicKey.AsSpan());
}
