// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Framework.Injection;
using Nalix.Network.Connections;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Internal.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Routing;

/// <summary>What reaches the dispatcher or a group for a connection of a real hub while that connection closes.</summary>
[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class DispatchChannelClosingTests : IDisposable
{
    private readonly ConnectionHub _hub = new();

    public DispatchChannelClosingTests() => InstanceManager.Instance.Register<IConnectionHub>(_hub);

    public void Dispose()
    {
        _hub.Dispose();
        _ = InstanceManager.Instance.RemoveInstance(typeof(IConnectionHub));
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("unregister")]
    [InlineData("hub")]
    public void Push_WhileTheConnectionIsUnregistered_RefusesThePacket(string closedBy)
    {
        using DispatchChannel<IPacket> channel = new();
        LeaseCount leases = new();

        // Subscribed after the dispatcher, so it runs when the dispatcher has already let go of the connection.
        _hub.ConnectionUnregistered += connection => channel.Push(connection, new CountedLease(leases));

        _ = this.PushAndClose(channel, leases, closedBy);

        Assert.Equal(0, channel.TotalConnections);
        Assert.Equal(0, channel.TotalPackets);
        Assert.Equal(0, leases.Held);
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("unregister")]
    public void Push_WhileTheConnectionIsUnregistered_DoesNotKeepTheConnection(string closedBy)
    {
        using DispatchChannel<IPacket> channel = new();
        LeaseCount leases = new();
        _hub.ConnectionUnregistered += connection => channel.Push(connection, new CountedLease(leases));

        WeakReference closed = this.PushAndClose(channel, leases, closedBy);

        // A worker purges the ready entry the connection left behind.
        Assert.False(channel.TryClaim(out _));
        bool collected = SpinWait.SpinUntil(
            () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return !closed.IsAlive;
            },
            TimeSpan.FromSeconds(10));

        Assert.True(collected, "the dispatcher still holds the closed connection");
        GC.KeepAlive(channel);
    }

    [Fact]
    public async Task Push_WhileManyConnectionsClose_LeavesNoConnectionNoGroupAndNoLease()
    {
        const int connections = 2_000;
        const int pushers = 4;

        using DispatchChannel<IPacket> channel = new();
        InMemoryGroupStore groups = new();
        using GroupMembershipObserver observer = new(_hub, groups);
        LeaseCount leases = new();
        FakeConnection[] open = [.. Enumerable.Range(0, connections).Select(static _ => new FakeConnection())];
        foreach (FakeConnection connection in open)
        {
            _hub.RegisterConnection(connection);
        }

        int next = -1;
        int closed = 0;
        List<Task> work = [];
        for (int i = 0; i < pushers; i++)
        {
            int seed = i;
            work.Add(Task.Factory.StartNew(() =>
            {
                Random random = new(seed);
                while (Volatile.Read(ref closed) < connections)
                {
                    // Around the ones being closed right now, where a packet or a group request meets the close.
                    int index = Math.Clamp(Volatile.Read(ref next) + random.Next(-2, 3), 0, connections - 1);
                    channel.Push(open[index], new CountedLease(leases));
                    _ = groups.AddToGroupAsync("room-" + (index % 7), open[index]);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        for (int i = 0; i < 2; i++)
        {
            work.Add(Task.Factory.StartNew(() =>
            {
                for (int index = Interlocked.Increment(ref next); index < connections; index = Interlocked.Increment(ref next))
                {
                    if (index % 2 == 0)
                    {
                        open[index].Dispose();
                    }
                    else
                    {
                        _hub.UnregisterConnection(open[index]);
                    }

                    _ = Interlocked.Increment(ref closed);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
        }

        await Task.WhenAll(work).WaitAsync(TimeSpan.FromMinutes(1));

        string report = groups.GenerateReport();
        Assert.Equal(0, _hub.Count);
        Assert.Equal(0, channel.TotalConnections);
        Assert.Equal(0, channel.TotalPackets);
        Assert.Contains("Active Groups      : 0", report, StringComparison.Ordinal);
        Assert.Contains("Total Memberships  : 0", report, StringComparison.Ordinal);
        Assert.Equal(0, leases.Held);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference PushAndClose(DispatchChannel<IPacket> channel, LeaseCount leases, string closedBy)
    {
        Connection connection = new(
            new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp),
            new SimpleOpCodeExtractor(),
            new IPEndPoint(IPAddress.Loopback, 0));
        _hub.RegisterConnection(connection);
        channel.Push(connection, new CountedLease(leases));

        switch (closedBy)
        {
            case "connection":
                connection.Dispose();
                break;
            case "unregister":
                _hub.UnregisterConnection(connection);
                break;
            default:
                _hub.Dispose();
                break;
        }

        Assert.True(connection.IsDisposed);
        return new WeakReference(connection);
    }

    /// <summary>The leases that were made and not released since.</summary>
    private sealed class LeaseCount
    {
        public int Held;
    }

    private sealed class CountedLease : IBufferLease
    {
        private readonly LeaseCount _count;
        private readonly byte[] _buffer = new byte[PacketHeader.Size];

        public CountedLease(LeaseCount count)
        {
            _count = count;
            this.Retain();
        }

        public int Length => _buffer.Length;

        public bool EncryptedOnWire { get; set; }

        public int Capacity => _buffer.Length;

        public Span<byte> Span => _buffer;

        public Span<byte> SpanFull => _buffer;

        public ReadOnlyMemory<byte> Memory => _buffer;

        public void Retain() => _ = Interlocked.Increment(ref _count.Held);

        public void Dispose() => _ = Interlocked.Decrement(ref _count.Held);

        public void CommitLength(int length) { }

        public bool ReleaseOwnership(out byte[]? buffer, out int start, out int length)
        {
            buffer = null;
            start = 0;
            length = 0;
            return false;
        }
    }
}
