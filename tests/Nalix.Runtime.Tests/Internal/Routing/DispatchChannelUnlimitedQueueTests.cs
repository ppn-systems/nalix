// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Environment.Configuration;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Routing;
using Nalix.Runtime.Options;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Routing;

/// <summary>The queue of a connection without a limit (<see cref="DispatchOptions.MaxPerConnectionQueue"/> = 0).</summary>
[Collection(TestCollections.DispatchLoad)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class DispatchChannelUnlimitedQueueTests : IDisposable
{
    private readonly DispatchOptions _options = ConfigurationManager.Instance.Get<DispatchOptions>();
    private readonly int _configuredQueue;

    public DispatchChannelUnlimitedQueueTests()
    {
        _configuredQueue = _options.MaxPerConnectionQueue;
        _options.MaxPerConnectionQueue = 0;
    }

    public void Dispose() => _options.MaxPerConnectionQueue = _configuredQueue;

    [Fact]
    public async Task RemoveConnection_WhileOthersPushAndDequeue_ReleasesEveryLeaseOnce()
    {
        const int rounds = 3_000;
        const int queued = 64;
        const int pushed = 32;

        using DispatchChannel<IPacket> channel = new();
        Action<IConnection> remove = typeof(DispatchChannel<IPacket>)
            .GetMethod("RemoveConnection", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Action<IConnection>>(channel);
        FakeConnection connection = null!;
        CountedLease[] leases = null!;
        Exception? error = null;
        int wrong = 0;

        // Every round has a connection of its own, prepared and judged while the four threads wait at the barrier.
        using Barrier round = new(4, barrier =>
        {
            if (barrier.CurrentPhaseNumber % 2 == 0)
            {
                connection = new FakeConnection();
                leases = [.. Enumerable.Range(0, queued + (2 * pushed)).Select(static _ => new CountedLease())];
                for (int i = 0; i < queued; i++)
                {
                    channel.Push(connection, leases[i]);
                }
            }
            else
            {
                wrong += leases.Count(static lease => lease.Releases != 1);
            }
        });

        Task[] work =
        [
            Run(() => Push(queued)),
            Run(() => Push(queued + pushed)),
            Run(() =>
            {
                connection.Dispose();
                remove(connection);
            }),
            Run(() =>
            {
                while (channel.TryClaim(out IDispatchSession? session))
                {
                    using (session)
                    {
                        while (session.TryDequeue(out IBufferLease? lease))
                        {
                            lease.Dispose();
                        }
                    }
                }
            })
        ];
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Null(error);
        Assert.Equal(0, wrong);
        Assert.Equal(0, channel.TotalConnections);
        Assert.Equal(0, channel.TotalPackets);

        void Push(int first)
        {
            for (int i = first; i < first + pushed; i++)
            {
                channel.Push(connection, leases[i]);
            }
        }

        Task Run(Action step) => Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < rounds; i++)
            {
                round.SignalAndWait();
                try
                {
                    step();
                }
                catch (Exception ex)
                {
                    // Kept for the assertion: the other three threads still wait for this one at the barrier.
                    error ??= ex;
                }

                round.SignalAndWait();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private sealed class CountedLease : IBufferLease
    {
        private readonly byte[] _buffer = new byte[PacketHeader.Size];
        private int _releases;

        public int Releases => Volatile.Read(ref _releases);

        public int Length => _buffer.Length;

        public bool EncryptedOnWire { get; set; }

        public int Capacity => _buffer.Length;

        public Span<byte> Span => _buffer;

        public Span<byte> SpanFull => _buffer;

        public ReadOnlyMemory<byte> Memory => _buffer;

        public void Retain() => _ = Interlocked.Decrement(ref _releases);

        public void Dispose() => _ = Interlocked.Increment(ref _releases);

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
