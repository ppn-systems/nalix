// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Hosting;
using Nalix.Runtime.Routing;
using Nalix.Traversal.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Traversal.Tests;

/// <summary>
/// Verifies how <see cref="TraversalApplicationBuilderExtensions.UseTraversal"/> wires the traversal handlers.
/// </summary>
public sealed class TraversalApplicationBuilderExtensionsTests
{
    [Fact]
    public void UseTraversal_WhenDispatchOptionsAreConfigured_RegistersReflectorInitHandler()
    {
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        Action<PacketDispatchOptions<IPacket>>? configureDispatch = null;
        _ = builder.ConfigureDispatchOptions(Arg.Do<Action<PacketDispatchOptions<IPacket>>>(configure => configureDispatch = configure))
            .Returns(builder);

        _ = builder.UseTraversal();

        // The host runs this callback when it creates the packet dispatch, at activation.
        Assert.NotNull(configureDispatch);
        PacketDispatchOptions<IPacket> options = new();
        configureDispatch(options);

        Assert.True(DispatchProbe.TryResolve(options, (ushort)ProtocolOpCode.TRAVERSAL_REFLECTOR_INIT, out _));
        Assert.True(DispatchProbe.TryResolve(options, (ushort)ProtocolOpCode.TRAVERSAL_PEER_SIGNAL, out _));
    }
}
