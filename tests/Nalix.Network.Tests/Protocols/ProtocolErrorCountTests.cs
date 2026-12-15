// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Protocols;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Protocols;

public sealed class ProtocolErrorCountTests
{
    [Fact]
    public void PostProcessMessage_WhenOnPostProcessThrows_CountsOneError()
    {
        using ThrowingPostProcessProtocol protocol = new();
        IConnection connection = Substitute.For<IConnection>();
        IConnectionEventArgs args = Substitute.For<IConnectionEventArgs>();
        _ = args.Connection.Returns(connection);

        protocol.PostProcessMessage(null, args);

        Assert.Equal(1UL, protocol.TotalErrors);
        connection.Received(1).Disconnect();
    }

    [Fact]
    public void PostProcessMessage_WhenOnPostProcessThrowsTwice_CountsTwoErrors()
    {
        using ThrowingPostProcessProtocol protocol = new();
        IConnectionEventArgs args = Substitute.For<IConnectionEventArgs>();
        _ = args.Connection.Returns(Substitute.For<IConnection>());

        protocol.PostProcessMessage(null, args);
        protocol.PostProcessMessage(null, args);

        Assert.Equal(2UL, protocol.TotalErrors);
    }

    private sealed class ThrowingPostProcessProtocol : Protocol
    {
        public override IFrameProcessor FrameProcessor => throw new NotSupportedException();

        public override IOpCodeExtractor OpCodeExtractor => throw new NotSupportedException();

        public override void ProcessMessage(object? sender, IConnectionEventArgs args)
        {
        }

        protected override void OnPostProcess(IConnectionEventArgs args) => throw new InvalidOperationException("post-process failed");
    }
}
