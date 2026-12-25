// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Configuration;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Routing;
using Nalix.Runtime.Options;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching;

[Collection(TestCollections.DispatchLoad)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PacketDispatchChannelConcurrencyTests : IDisposable
{
    private const ushort OpCode = 1;

    private readonly DispatchOptions _options = ConfigurationManager.Instance.Get<DispatchOptions>();
    private readonly int _configuredQueue;

    public PacketDispatchChannelConcurrencyTests() => _configuredQueue = _options.MaxPerConnectionQueue;

    public void Dispose() => _options.MaxPerConnectionQueue = _configuredQueue;

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task HandlePacket_WhenWorkersAreGoingToSleep_DispatchesEveryPacket(int workers)
    {
        const int packets = 100_000;

        using SemaphoreSlim dispatched = new(0);
        using PacketDispatchChannel channel = Start(workers, (_, _) => dispatched.Release());
        using FakeConnection connection = new() { PacketClassifier = new FixedOpCode() };
        CountedLease lease = new(sequence: 1);

        for (int i = 0; i < packets; i++)
        {
            channel.HandlePacket(lease, connection);

            Assert.True(await dispatched.WaitAsync(TimeSpan.FromSeconds(10)), $"packet {i} was never dispatched");
        }
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(0)] // no limit
    public async Task HandlePacket_WhileConnectionsOpenAndClose_DispatchesOrReleasesEachPacketOnceInOrder(int maxPerConnectionQueue)
    {
        _options.MaxPerConnectionQueue = maxPerConnectionQueue;

        const int producers = 32;
        const int workers = 8;
        const int liveConnections = 1_000;
        const int packets = 1_000_000;

        ConcurrentDictionary<IConnection, Received> received = new();
        int outOfOrder = 0;
        int dispatched = 0;
        using PacketDispatchChannel channel = Start(workers, (_, context) =>
        {
            _ = Interlocked.Increment(ref dispatched);
            Received state = received[context.Connection];
            int sequence = context.Packet.Header.SequenceId;
            if (sequence <= state.Last)
            {
                _ = Interlocked.Increment(ref outOfOrder);
            }

            state.Last = sequence;
        });

        DispatchChannel<IPacket> queue = GetField<DispatchChannel<IPacket>>(channel, "_dispatch");
        MethodInfo remove = typeof(DispatchChannel<IPacket>).GetMethod("RemoveConnection", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ConcurrentBag<CountedLease> leases = [];
        ConcurrentBag<FakeConnection> open = [];

        Task[] senders = [.. Enumerable.Range(0, producers).Select(producer => Task.Factory.StartNew(() =>
        {
            Random random = new(producer);
            (FakeConnection Connection, int Sent, int Lifetime)[] slots =
                new (FakeConnection, int, int)[(liveConnections / producers) + (producer < liveConnections % producers ? 1 : 0)];

            for (int i = 0; i < (packets / producers) + (producer < packets % producers ? 1 : 0); i++)
            {
                ref (FakeConnection Connection, int Sent, int Lifetime) slot = ref slots[i % slots.Length];
                if (slot.Connection is null)
                {
                    slot = (new FakeConnection { PacketClassifier = new FixedOpCode() }, 0, random.Next(50, 1_500));
                    received[slot.Connection] = new Received();
                }

                CountedLease lease = new(++slot.Sent);
                leases.Add(lease);
                channel.HandlePacket(lease, slot.Connection);
                lease.Dispose(); // the transport's own reference

                if (slot.Sent == slot.Lifetime)
                {
                    slot.Connection.Dispose();
                    _ = remove.Invoke(queue, [slot.Connection]);
                    slot = default;
                }
            }

            foreach ((FakeConnection Connection, int Sent, int Lifetime) slot in slots)
            {
                if (slot.Connection is not null)
                {
                    open.Add(slot.Connection);
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];

        await Task.WhenAll(senders).WaitAsync(TimeSpan.FromMinutes(3));
        await WaitUntilAsync(() => queue.TotalPackets == 0 && !queue.HasClaimableConnection &&
                                   GetField<int[]>(channel, "_parked").All(static p => Volatile.Read(ref p) == 1));

        Assert.Equal(packets, leases.Count);
        Assert.Equal(0, leases.Count(static l => l.References != 0));
        Assert.Equal(0, outOfOrder);
        // Removal and full queues drop some; a run dispatches far more than this floor.
        Assert.True(dispatched > packets / 10, $"only {dispatched} packets reached the handler");
        Assert.Equal(0, queue.ReadyConnections);
        Assert.All(queue.PendingPerPriority, static count => Assert.Equal(0, count));
        Assert.Contains($"IdleWorkers          : {workers}", channel.GenerateReport(), StringComparison.Ordinal);

        foreach (FakeConnection connection in open)
        {
            connection.Dispose();
            _ = remove.Invoke(queue, [connection]);
        }

        Assert.Equal(0, queue.TotalConnections);
        Assert.Equal(0, queue.TotalPackets);
    }

    private static PacketDispatchChannel Start(int workers, Action<object?, PacketContext<IPacket>> handler)
    {
        PacketDispatchChannel channel = new(options =>
        {
            options.Drain.Count = workers;
            ((IPacketHandlerBuilder<IPacket>)options).RegisterHandler(
                OpCode,
                new PacketMetadata(new PacketOpcodeAttribute(OpCode), null, new PacketPermissionAttribute(PermissionLevel.NONE), null, null),
                "Record",
                instance: null,
                typeof(void),
                expectedPacketType: typeof(MemoryPacket),
                (instance, context) =>
                {
                    handler(instance, context);
                    return default;
                });
        });
        channel.Activate();
        return channel;
    }

    private static T GetField<T>(PacketDispatchChannel channel, string name)
        => (T)typeof(PacketDispatchChannel).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(channel)!;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(60), "the dispatcher never came to rest");
            await Task.Delay(5);
        }
    }

    private sealed class Received
    {
        public int Last;
    }

    private sealed class FixedOpCode : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => OpCode;
    }

    /// <summary>Starts with the caller's reference and counts those the channel takes and drops.</summary>
    private sealed class CountedLease : IBufferLease
    {
        private readonly byte[] _buffer = new byte[PacketHeader.Size];
        private int _references = 1;

        public CountedLease(int sequence)
        {
            PacketHeader header = default;
            header.OpCode = OpCode;
            header.Priority = PacketPriority.NONE;
            header.SequenceId = (ushort)sequence;
            MemoryMarshal.Write(_buffer, in header);
        }

        public int References => Volatile.Read(ref _references);

        public int Length => _buffer.Length;

        public bool EncryptedOnWire { get; set; }

        public int Capacity => _buffer.Length;

        public Span<byte> Span => _buffer;

        public Span<byte> SpanFull => _buffer;

        public ReadOnlyMemory<byte> Memory => _buffer;

        public void Retain() => _ = Interlocked.Increment(ref _references);

        public void Dispose() => _ = Interlocked.Decrement(ref _references);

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
