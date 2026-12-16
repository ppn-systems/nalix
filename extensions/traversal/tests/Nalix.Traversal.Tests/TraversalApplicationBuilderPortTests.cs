// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Hosting;
using Nalix.Traversal.Options;
using Nalix.Traversal.Reflector;
using NSubstitute;

namespace Nalix.Traversal.Tests;

/// <summary>
/// Verifies which port the reflector relay registered by <see cref="TraversalApplicationBuilderExtensions.UseTraversal"/> listens on.
/// </summary>
public sealed class TraversalApplicationBuilderPortTests
{
    [Fact]
    public void UseTraversal_WhenReflectorPortIsConfiguredAfterwards_RelayListensOnConfiguredPort()
    {
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        Func<IListener>? listenerFactory = null;
        _ = builder.AddListener(Arg.Do<Func<IListener>>(factory => listenerFactory = factory)).Returns(builder);

        ReflectorOptions options = ConfigurationManager.Instance.Get<ReflectorOptions>();
        ushort originalPort = options.Port;
        ushort configuredPort = ReserveFreeUdpPort();

        try
        {
            _ = builder.UseTraversal();

            // builder.Configure<ReflectorOptions>(...) runs its callback only at Build, after UseTraversal returned,
            // and listeners are created later still, at activation.
            options.Port = configuredPort;

            Assert.NotNull(listenerFactory);
            using IListener relay = listenerFactory();
            relay.Activate();

            EndPoint? local = ((ReflectorRelay)relay).LocalEndPoint;
            Assert.Equal(configuredPort, ((IPEndPoint)local!).Port);
        }
        finally
        {
            options.Port = originalPort;
        }
    }

    private static ushort ReserveFreeUdpPort()
    {
        using UdpClient reservation = new(new IPEndPoint(IPAddress.Any, 0));
        return (ushort)((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    }
}
