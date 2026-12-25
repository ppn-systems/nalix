// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Routing;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Routing;

public sealed partial class DispatchChannelTests
{
    #region Claiming

    [Theory]
    [InlineData(PacketPriority.NONE, PacketPriority.HIGH)]
    [InlineData(PacketPriority.LOW, PacketPriority.URGENT)]
    [InlineData(PacketPriority.NONE, PacketPriority.LOW, PacketPriority.MEDIUM, PacketPriority.HIGH, PacketPriority.URGENT)]
    public void TryClaim_WhenSeveralPrioritiesStayReady_ServesEachInProportionToItsWeight(params PacketPriority[] priorities)
    {
        const int rounds = 100;

        using DispatchChannel<FakePacket> channel = new();
        Dictionary<IConnection, PacketPriority> levels = [];
        foreach (PacketPriority priority in priorities)
        {
            FakeConnection connection = new() { Level = PermissionLevel.USER };
            levels.Add(connection, priority);
            channel.Push(connection, CreatePacketLease(1, priority));
        }

        // Default weights: 1,2,4,8,16.
        int weightSum = priorities.Sum(static p => 1 << (int)p);
        Dictionary<PacketPriority, int> claims = priorities.ToDictionary(static p => p, static _ => 0);

        for (int i = 0; i < rounds * weightSum; i++)
        {
            Assert.True(channel.TryClaim(out IDispatchSession session));
            IConnection connection = session.Connection;
            PacketPriority priority = levels[connection];
            DequeueOne(session);
            session.Dispose();
            channel.Push(connection, CreatePacketLease(1, priority));
            claims[priority]++;
        }

        foreach (PacketPriority priority in priorities)
        {
            Assert.Equal(rounds << (int)priority, claims[priority]);
        }
    }

    [Fact]
    public void TryClaim_WhenSomeConnectionsSendWithoutEnd_GivesEveryConnectionItsTurn()
    {
        const int packetsPerFiniteConnection = 5;

        using DispatchChannel<FakePacket> channel = new();
        FakeConnection[] endless = [new(), new(), new(), new()];
        FakeConnection[] finite = [new(), new(), new(), new()];
        Dictionary<IConnection, int> claims = [];
        foreach (FakeConnection connection in endless.Concat(finite))
        {
            claims.Add(connection, 0);
        }

        foreach (FakeConnection connection in endless)
        {
            channel.Push(connection, CreatePacketLease(1, PacketPriority.NONE));
        }

        foreach (FakeConnection connection in finite)
        {
            for (int i = 1; i <= packetsPerFiniteConnection; i++)
            {
                channel.Push(connection, CreatePacketLease(i, PacketPriority.NONE));
            }
        }

        for (int i = 0; i < claims.Count * packetsPerFiniteConnection; i++)
        {
            Assert.True(channel.TryClaim(out IDispatchSession session));
            IConnection connection = session.Connection;
            DequeueOne(session);
            if (endless.Contains(connection))
            {
                channel.Push(connection, CreatePacketLease(1, PacketPriority.NONE));
            }

            session.Dispose();
            claims[connection]++;
        }

        Assert.All(claims.Values, count => Assert.Equal(packetsPerFiniteConnection, count));
    }

    [Fact]
    public void TryClaim_AfterStaleEntriesArePurgedWithoutPaying_KeepsTheWeightedShares()
    {
        using DispatchChannel<FakePacket> channel = new();
        FakeConnection[] dead = [.. Enumerable.Range(0, 10).Select(static _ => new FakeConnection())];
        foreach (FakeConnection connection in dead)
        {
            channel.Push(connection, CreatePacketLease(1, PacketPriority.NONE));
        }

        foreach (FakeConnection connection in dead)
        {
            InvokeRemoveConnection(channel, connection);
        }

        Assert.False(channel.TryClaim(out _));

        FakeConnection low = new() { Level = PermissionLevel.USER };
        FakeConnection high = new() { Level = PermissionLevel.USER };
        channel.Push(low, CreatePacketLease(1, PacketPriority.NONE));
        channel.Push(high, CreatePacketLease(1, PacketPriority.HIGH));
        StringBuilder order = new();
        for (int i = 0; i < 18; i++)
        {
            Assert.True(channel.TryClaim(out IDispatchSession session));
            IConnection connection = session.Connection;
            DequeueOne(session);
            session.Dispose();
            channel.Push(connection, CreatePacketLease(1, connection == low ? PacketPriority.NONE : PacketPriority.HIGH));
            _ = order.Append(connection == low ? 'L' : 'H');
        }

        Assert.Equal("HHHHHHHHLHHHHHHHHL", order.ToString());
    }

    /// <summary>With one priority there is nothing to weigh, so no budget can run out between two claimers.</summary>
    [Fact]
    public void TryClaim_WithOnePriorityAndSeveralClaimers_NeverFailsWhileConnectionsAreReady()
    {
        const int claimers = 4;
        const int claimsPerThread = 50_000;

        using DispatchChannel<FakePacket> channel = new();
        for (int i = 0; i < 64; i++)
        {
            channel.Push(new FakeConnection(), CreatePacketLease(1, PacketPriority.NONE));
        }

        int failed = 0;
        using Barrier start = new(claimers);
        Thread[] threads = new Thread[claimers];
        for (int t = 0; t < threads.Length; t++)
        {
            threads[t] = new Thread(() =>
            {
                start.SignalAndWait();
                for (int i = 0; i < claimsPerThread; i++)
                {
                    if (!channel.TryClaim(out IDispatchSession session))
                    {
                        _ = Interlocked.Increment(ref failed);
                        continue;
                    }

                    IConnection connection = session.Connection;
                    DequeueOne(session);
                    channel.Push(connection, CreatePacketLease(1, PacketPriority.NONE));
                    session.Dispose();
                }
            });
            threads[t].Start();
        }

        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
        }

        Assert.Equal(0, failed);
    }

    #endregion

    #region Sessions

    [Fact]
    public void Dispose_WhenSessionIsAlreadyClosed_DoesNotReleaseTheConnectionAgain()
    {
        using DispatchChannel<FakePacket> channel = new();
        FakeConnection connection = new();
        channel.Push(connection, CreatePacketLease(1, PacketPriority.NONE));
        channel.Push(connection, CreatePacketLease(2, PacketPriority.NONE));
        Assert.True(channel.TryClaim(out IDispatchSession session));
        DequeueOne(session);

        session.Dispose();
        session.Dispose();

        Assert.Equal(1, channel.PendingPerPriority[(int)PacketPriority.NONE]);
        Assert.False(session.TryDequeue(out _));
        Assert.Equal(1, channel.TotalPackets);
    }

    [Fact]
    public void TryClaim_WhenConnectionWasClaimedBefore_ReopensItsSession()
    {
        using DispatchChannel<FakePacket> channel = new();
        FakeConnection connection = new();
        channel.Push(connection, CreatePacketLease(1, PacketPriority.NONE));
        channel.Push(connection, CreatePacketLease(2, PacketPriority.NONE));
        Assert.True(channel.TryClaim(out IDispatchSession first));
        DequeueOne(first);
        first.Dispose();

        Assert.True(channel.TryClaim(out IDispatchSession second));

        Assert.Same(first, second);
        Assert.True(second.TryDequeue(out IBufferLease? lease));
        Assert.Equal(2, ReadSequenceId(lease));
        second.Dispose();
    }

    #endregion

    #region ReadyConnections

    [Fact]
    public void ReadyConnections_WhileConnectionsPushAreClaimedDrainedAndRemoved_CountsThoseWithPackets()
    {
        using DispatchChannel<FakePacket> channel = new();
        FakeConnection[] connections = [new(), new(), new()];
        Assert.Equal(0, channel.ReadyConnections);

        foreach (FakeConnection connection in connections)
        {
            channel.Push(connection, CreatePacketLease(1, PacketPriority.NONE));
            channel.Push(connection, CreatePacketLease(2, PacketPriority.HIGH));
        }

        Assert.Equal(3, channel.ReadyConnections);

        Assert.True(channel.TryClaim(out IDispatchSession session));
        Assert.Equal(3, channel.ReadyConnections);

        while (session.TryDequeue(out IBufferLease? lease))
        {
            lease.Dispose();
        }

        session.Dispose();
        Assert.Equal(2, channel.ReadyConnections);

        InvokeRemoveConnection(channel, connections.First(c => c != session.Connection));
        Assert.Equal(1, channel.ReadyConnections);

        Assert.True(channel.TryClaim(out IDispatchSession last));
        InvokeRemoveConnection(channel, last.Connection);
        Assert.Equal(0, channel.ReadyConnections);
        last.Dispose();
        Assert.Equal(0, channel.ReadyConnections);
    }

    #endregion

    private static void DequeueOne(IDispatchSession session)
    {
        Assert.True(session.TryDequeue(out IBufferLease? lease));
        lease.Dispose();
    }
}
