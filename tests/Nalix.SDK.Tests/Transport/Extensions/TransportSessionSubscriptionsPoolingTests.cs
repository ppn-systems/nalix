// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Framework.Memory.Objects;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed class TransportSessionSubscriptionsPoolingTests
{
    [Fact]
    public void On_WithPredicateThatRejectsPacket_ReturnsPacketToPool()
    {
        long returned = CountPoolReturns(session =>
        {
            using IDisposable sub = session.On(static (IPacket _) => false, static (IPacket _) => { });
            session.RaiseMessage();
        });

        Assert.True(returned > 0, "A packet the predicate rejected was never returned to the pool.");
    }

    [Fact]
    public void On_WithPredicateThatThrows_ReturnsPacketToPool()
    {
        long returned = CountPoolReturns(session =>
        {
            using IDisposable sub = session.On(
                static (IPacket _) => throw new InvalidOperationException("predicate failed"),
                static (IPacket _) => { });
            session.RaiseMessage();
        });

        Assert.True(returned > 0, "A packet whose predicate threw was never returned to the pool.");
    }

    [Fact]
    public void On_WithPredicateThatAcceptsPacket_LeavesPacketWithHandler()
    {
        IPacket? received = null;

        long returned = CountPoolReturns(session =>
        {
            using IDisposable sub = session.On(static (IPacket p) => p is Control, p => received = p);
            session.RaiseMessage();
        });

        Assert.NotNull(received);
        Assert.Equal(0, returned);
        (received as IDisposable)?.Dispose();
    }

    private static long CountPoolReturns(Action<RaisableFakeSession> act)
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        IObjectPoolManager? previous = PacketRegistry.Manager;
        using ObjectPoolManager pools = new();
        PacketRegistry.Configure(pools);

        try
        {
            RaisableFakeSession session = new();
            session.SetNextPacket(new Control());

            long before = pools.TotalReturnOperations;
            act(session);
            return pools.TotalReturnOperations - before;
        }
        finally
        {
            PacketRegistry.Configure(previous);
        }
    }
}
