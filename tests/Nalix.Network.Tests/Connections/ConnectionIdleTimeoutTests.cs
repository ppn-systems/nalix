// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Connections;

[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionIdleTimeoutTests
{
    [Fact]
    public void ResetIdleTimeout_AfterUpdate_RestoresConfiguredIdleTimeout()
    {
        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using Connection connection = new(socket, Substitute.For<IOpCodeExtractor>(), new IPEndPoint(IPAddress.Loopback, 0));
        int configured = connection.IdleTimeoutMs;

        connection.UpdateIdleTimeout(5000);
        ((IConnection)connection).ResetIdleTimeout();

        connection.IdleTimeoutMs.Should().Be(configured);
    }
}
