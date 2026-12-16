// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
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

    [Fact]
    public void On_TypedWithoutDisposeAfter_WhenOpcodeMatchesAnotherType_ReturnsPacketToPool()
    {
        bool handled = false;

        long returned = CountPoolReturns(session =>
        {
            using IDisposable sub = session.On<ControlOpCodeDecoy>(_ => handled = true, disposeAfter: false);
            session.RaiseMessage();
        });

        Assert.False(handled);
        Assert.True(returned > 0, "A packet of another type sharing the opcode was never returned to the pool.");
    }

    [Fact]
    public void On_TypedWithoutDisposeAfter_WhenPacketMatches_LeavesPacketWithHandler()
    {
        Control? received = null;

        long returned = CountPoolReturns(session =>
        {
            using IDisposable sub = session.On<Control>(p => received = p, disposeAfter: false);
            session.RaiseMessage();
        });

        Assert.NotNull(received);
        Assert.Equal(0, returned);
        received.Dispose();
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

    /// <summary>A packet type that claims the <see cref="Control"/> opcode but is not the type the registry deserializes for it.</summary>
    private sealed class ControlOpCodeDecoy : IPacket, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => Control.StaticOpCode;
        public int Length => 0;
        public PacketHeader Header { get; set; }
        public byte[] Serialize() => [];
        public int Serialize(Span<byte> buffer) => 0;
    }
}
