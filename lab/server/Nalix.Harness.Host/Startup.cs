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
using Nalix.Runtime.Options;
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
        ILogger logger,
        HarnessStateStore stateStore,
        HostSupervisorSignal supervisor)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(supervisor);

        // Relax anti-abuse per-IP quotas for high-concurrency loopback and load-generator testing.
        ConnectionQuotaOptions quota = ConfigurationManager.Instance.Get<ConnectionQuotaOptions>();
        quota.MaxConnectionsPerIpAddress = options.MaxConnectionsPerIp;
        quota.MaxConnectionsPerWindow = options.MaxConnectionsPerIp;
        quota.MaxConnectionsPerSubnet = options.MaxConnectionsPerIp;
        quota.MaxSubnetConnectionsPerWindow = options.MaxConnectionsPerIp;
        quota.MinConnectionIntervalMs = 0;
        quota.BurstThreshold = 100;

        // Configure trusted proxies, WebSocket X-Forwarded-For, and toggleable TCP Proxy Protocol v2.
        options.WriteTrustedProxiesFile(Nalix.Environment.IO.Directories.ConfigurationDirectory);
        bool hasTrustedProxies = options.TrustedProxyEntries.Count > 0;

        TrustedProxyOptions trustedOpts = ConfigurationManager.Instance.Get<TrustedProxyOptions>();
        trustedOpts.StoreFileName = HostOptions.TrustedProxiesFileName;
        trustedOpts.MaxConnectionsPerTrustedProxy = Math.Clamp(options.MaxConnections, 1, 100_000);
        trustedOpts.MaxAttemptsPerTrustedProxyWindow = 1_000_000;

        ForwardedHeadersOptions fwdOpts = ConfigurationManager.Instance.Get<ForwardedHeadersOptions>();
        fwdOpts.Enabled = hasTrustedProxies;
        fwdOpts.RequireTrustedProxy = true;
        fwdOpts.ClientIpHeader = ForwardedClientIpHeader.XForwardedFor;

        bool tcpProxy = supervisor.TcpProxyProtocolEnabled && hasTrustedProxies;
        ProxyProtocolOptions proxyOpts = ConfigurationManager.Instance.Get<ProxyProtocolOptions>();
        proxyOpts.Enabled = tcpProxy;
        proxyOpts.RequireTrustedProxy = tcpProxy;

        // Allow long-lived plaintext connections alongside encrypted AEAD sessions.
        ConfigurationManager.Instance.Get<TimingWheelOptions>().HandshakeTimeoutMs = 0;

        TokenBucketOptions bucketOptions = ConfigurationManager.Instance.Get<TokenBucketOptions>();
        bucketOptions.Partition = RateLimitPartition.Connection;
        bucketOptions.CapacityTokens = 1_000_000;
        bucketOptions.RefillTokensPerSecond = 10_000_000.0;
        bucketOptions.HardLockoutSeconds = 0;
        bucketOptions.AdaptiveThrottlingEnabled = false;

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
            .Configure<NetworkWebSocketOptions>(ws =>
            {
                ws.Port = options.WebSocketPort;
                ws.Path = options.WebSocketPath;
                ws.AllowMissingOrigin = true;
            })
            .Configure<ConnectionGuardOptions>(guard => guard.MaxConnections = options.MaxConnections)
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
            .MapHandlers(() => new ControlHandlers(options, connectionHub, stateStore, supervisor));

        _ = builder.MapTcp<DefaultProtocol>()
            .OnPort(options.TcpPort)
            .Bind();

        _ = builder.MapWebSocket<DefaultProtocol>()
            .OnPort(options.WebSocketPort)
            .WithPath(options.WebSocketPath)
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
