// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Routing;
using Nalix.Tunneling.Handlers;
using Nalix.Tunneling.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Tunneling.Tests;

/// <summary>
/// Verifies how <see cref="TunnelApplicationBuilderExtensions.UseTunneling"/> wires the tunneling handlers.
/// UseTunneling registers its options and registries in the process-wide <see cref="InstanceManager"/>, so each test
/// puts back what was registered before it.
/// </summary>
public sealed class TunnelApplicationBuilderExtensionsTests
{
    [Fact]
    public void UseTunneling_WhenDispatchOptionsAreConfigured_RegistersTunnelingHandlers()
    {
        using InstanceSnapshot snapshot = new();

        PacketDispatchOptions<IPacket> options = ConfigureDispatch();

        Assert.True(options.TryResolveHandler((ushort)ProtocolOpCode.TUNNEL_PROVIDE, out _));
        Assert.True(options.TryResolveHandler((ushort)ProtocolOpCode.TUNNEL_CONNECT, out _));
        Assert.True(options.TryResolveHandler((ushort)ProtocolOpCode.TUNNEL_READY, out _));
        Assert.True(options.TryResolveHandler((ushort)ProtocolOpCode.TUNNEL_PROOF, out _));
    }

    [Fact]
    public async Task UseTunneling_WhenProviderRegisters_UsesRegisteredProviderRegistry()
    {
        using InstanceSnapshot snapshot = new();
        PacketDispatchOptions<IPacket> options = ConfigureDispatch();
        ProviderHandler handler = ResolveController<ProviderHandler>(options, ProtocolOpCode.TUNNEL_PROVIDE);
        FakeConnection provider = new() { Level = PermissionLevel.USER };

        await handler.HandleProvideAsync(new FakePacketContext<TunnelProvide>(new TunnelProvide { ChannelId = 5 }, provider, new FakePacketSender()));

        ProviderRegistry? registry = InstanceManager.Instance.GetExistingInstance<ProviderRegistry>();
        Assert.NotNull(registry);
        Assert.True(registry.TryGetProvider(5, out IConnection? connection));
        Assert.Same(provider, connection);
    }

    [Fact]
    public async Task UseTunneling_WhenHostLoggerIsRegisteredBeforeDispatch_HandlersLogToIt()
    {
        using InstanceSnapshot snapshot = new();
        Action<PacketDispatchOptions<IPacket>> configureDispatch = UseTunnelingAndCaptureDispatch();

        // The host registers its logger at activation, after UseTunneling ran and before it builds the dispatch.
        ILogger logger = Substitute.For<ILogger>();
        _ = logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        InstanceManager.Instance.Register<ILogger>(logger);

        PacketDispatchOptions<IPacket> options = new();
        configureDispatch(options);

        ProviderHandler provider = ResolveController<ProviderHandler>(options, ProtocolOpCode.TUNNEL_PROVIDE);
        await provider.HandleProvideAsync(new FakePacketContext<TunnelProvide>(new TunnelProvide { ChannelId = 6 }, new FakeConnection { Level = PermissionLevel.USER }, new FakePacketSender()));
        Assert.Single(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log));

        logger.ClearReceivedCalls();

        // No provider is registered for this channel, so the consumer handler logs and refuses.
        ConsumerHandler consumer = ResolveController<ConsumerHandler>(options, ProtocolOpCode.TUNNEL_CONNECT);
        await consumer.HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 7 }, new FakeConnection { Level = PermissionLevel.USER }, new FakePacketSender()));
        Assert.Single(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log));
    }

    private static PacketDispatchOptions<IPacket> ConfigureDispatch()
    {
        Action<PacketDispatchOptions<IPacket>> configureDispatch = UseTunnelingAndCaptureDispatch();

        // The host runs this callback when it creates the packet dispatch, at activation.
        PacketDispatchOptions<IPacket> options = new();
        configureDispatch(options);
        return options;
    }

    private static Action<PacketDispatchOptions<IPacket>> UseTunnelingAndCaptureDispatch()
    {
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        Action<PacketDispatchOptions<IPacket>>? configureDispatch = null;
        _ = builder.ConfigureDispatchOptions(Arg.Do<Action<PacketDispatchOptions<IPacket>>>(configure => configureDispatch = configure))
            .Returns(builder);

        _ = builder.UseTunneling();

        Assert.NotNull(configureDispatch);
        return configureDispatch;
    }

    private static TController ResolveController<TController>(PacketDispatchOptions<IPacket> options, ProtocolOpCode opCode)
        where TController : class
    {
        Assert.True(options.TryResolveHandler((ushort)opCode, out PacketHandler<IPacket> handler));
        return Assert.IsType<TController>(handler.Instance);
    }

    /// <summary>
    /// Records the instances UseTunneling replaces in <see cref="InstanceManager"/> and puts them back on dispose.
    /// </summary>
    private sealed class InstanceSnapshot : IDisposable
    {
        private readonly ILogger? _logger = InstanceManager.Instance.GetExistingInstance<ILogger>();
        private readonly TunnelOptions? _options = InstanceManager.Instance.GetExistingInstance<TunnelOptions>();
        private readonly TunnelRegistry? _tunnelRegistry = InstanceManager.Instance.GetExistingInstance<TunnelRegistry>();
        private readonly ProviderRegistry? _providerRegistry = InstanceManager.Instance.GetExistingInstance<ProviderRegistry>();
        private readonly TunnelSessionRegistry? _sessionRegistry = InstanceManager.Instance.GetExistingInstance<TunnelSessionRegistry>();

        public void Dispose()
        {
            Restore(_logger);
            Restore(_options);
            Restore(_tunnelRegistry);
            Restore(_providerRegistry);
            Restore(_sessionRegistry);
        }

        private static void Restore<T>(T? previous) where T : class
        {
            if (previous is null)
            {
                _ = InstanceManager.Instance.RemoveInstance(typeof(T));
            }
            else
            {
                InstanceManager.Instance.Register<T>(previous);
            }
        }
    }
}
