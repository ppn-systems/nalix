// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Framework.Injection;
using Nalix.Runtime.Internal.Routing;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Routing;

[Collection(TestCollections.ProcessWideServices)]
public sealed class DispatchChannelHubSubscriptionTests : IDisposable
{
    private readonly IConnectionHub? _previousHub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
    private readonly IConnectionHub _hub = Substitute.For<IConnectionHub>();

    public DispatchChannelHubSubscriptionTests() => InstanceManager.Instance.Register(_hub);

    public void Dispose()
    {
        _ = InstanceManager.Instance.RemoveInstance(typeof(IConnectionHub));
        if (_previousHub is not null)
        {
            InstanceManager.Instance.Register(_previousHub);
        }
    }

    [Fact]
    public void Dispose_WhenAnotherHubWasRegistered_UnsubscribesFromTheOriginalHub()
    {
        IConnectionHub replacement = Substitute.For<IConnectionHub>();
        DispatchChannel<IPacket> channel = new();
        InstanceManager.Instance.Register(replacement);

        channel.Dispose();

        _hub.Received(1).ConnectionUnregistered += Arg.Any<Action<IConnection>>();
        _hub.Received(1).ConnectionUnregistered -= Arg.Any<Action<IConnection>>();
        replacement.DidNotReceive().ConnectionUnregistered -= Arg.Any<Action<IConnection>>();
    }

    [Fact]
    public void Dispose_WhenHubWasRemoved_UnsubscribesFromTheOriginalHub()
    {
        DispatchChannel<IPacket> channel = new();
        _ = InstanceManager.Instance.RemoveInstance(typeof(IConnectionHub));

        channel.Dispose();

        _hub.Received(1).ConnectionUnregistered -= Arg.Any<Action<IConnection>>();
    }
}
