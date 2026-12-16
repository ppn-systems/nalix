// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Tcp;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.TcpListener;

[Collection(TestCollections.NetworkConfig)]
public sealed class TcpListenerProxyOptionsValidationTests
{
    private sealed class TestTcpListener(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : TcpListenerBase(port, protocol, hub, guard);

    [Fact]
    public void Constructor_ProxyProtocolEnabledWithoutTrustedProxyRequirement_Throws()
    {
        using ConfigurationOptionsScope<ProxyProtocolOptions> scope = new();
        scope.Options.Enabled = true;
        scope.Options.RequireTrustedProxy = false;
        using ConnectionHub hub = new();

        Action create = () => new TestTcpListener((ushort)TestPorts.Next(), CreateProtocol(), hub, Substitute.For<IConnectionGuard>()).Dispose();

        _ = create.Should().Throw<ArgumentException>()
            .WithMessage($"*{nameof(ProxyProtocolOptions.RequireTrustedProxy)}*");
    }

    [Fact]
    public void Constructor_ProxyProtocolEnabledWithTrustedProxyRequirement_DoesNotThrow()
    {
        using ConfigurationOptionsScope<ProxyProtocolOptions> scope = new();
        scope.Options.Enabled = true;
        scope.Options.RequireTrustedProxy = true;
        using ConnectionHub hub = new();

        Action create = () => new TestTcpListener((ushort)TestPorts.Next(), CreateProtocol(), hub, Substitute.For<IConnectionGuard>()).Dispose();

        _ = create.Should().NotThrow();
    }

    private static IProtocol CreateProtocol()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        return protocol;
    }
}
