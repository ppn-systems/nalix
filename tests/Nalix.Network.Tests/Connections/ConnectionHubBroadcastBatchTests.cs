// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Connections;

[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionHubBroadcastBatchTests
{
    [Fact]
    public async Task BroadcastAsync_GenericSenderWithBroadcastBatchSize_KeepsAtMostOneBatchInFlight()
    {
        ConnectionHubOptions options = ConfigurationManager.Instance.Get<ConnectionHubOptions>();
        int previous = options.BroadcastBatchSize;
        options.BroadcastBatchSize = 2;

        try
        {
            using ConnectionHub hub = new();
            for (ulong id = 1; id <= 6; id++)
            {
                IConnection connection = Substitute.For<IConnection>();
                connection.ConnectionId.Returns(id);
                hub.RegisterConnection(connection);
            }

            InFlightTracker tracker = new();

            await hub.BroadcastAsync(tracker, new TrackingSender()).WaitAsync(TimeSpan.FromSeconds(10));

            tracker.Completed.Should().Be(6);
            tracker.MaxInFlight.Should().BeLessThanOrEqualTo(2, "BroadcastBatchSize caps the sends awaited together");
        }
        finally
        {
            options.BroadcastBatchSize = previous;
        }
    }

    [Fact]
    public async Task BroadcastAsync_BufferWithBroadcastBatchSizeWhenConnectionsCloseAfterSnapshot_SendsToTheRest()
    {
        ConnectionHubOptions options = ConfigurationManager.Instance.Get<ConnectionHubOptions>();
        int previous = options.BroadcastBatchSize;
        options.BroadcastBatchSize = 1;

        try
        {
            using ConnectionHub hub = new();

            bool closed = false;
            IConnection disposedAfterSnapshot = Substitute.For<IConnection>();
            disposedAfterSnapshot.ConnectionId.Returns(1UL);
            disposedAfterSnapshot.IsDisposed.Returns(_ => closed);
            disposedAfterSnapshot.Transport.Returns(_ => throw new ObjectDisposedException("Connection"));

            // Still reports open, but its backing is already gone: it closed between the check and the read.
            IConnection closingDuringRead = Substitute.For<IConnection>();
            closingDuringRead.ConnectionId.Returns(2UL);
            closingDuringRead.Transport.Returns(_ => throw new ObjectDisposedException("Connection"));

            IConnection withoutTransport = Substitute.For<IConnection>();
            withoutTransport.ConnectionId.Returns(3UL);
            withoutTransport.Transport.Returns((IConnection.ITransport)null!);

            IConnection.ITransport healthyTransport1 = Substitute.For<IConnection.ITransport>();
            IConnection healthy1 = Substitute.For<IConnection>();
            healthy1.ConnectionId.Returns(4UL);
            healthy1.Transport.Returns(healthyTransport1);

            IConnection.ITransport healthyTransport2 = Substitute.For<IConnection.ITransport>();
            IConnection healthy2 = Substitute.For<IConnection>();
            healthy2.ConnectionId.Returns(5UL);
            healthy2.Transport.Returns(healthyTransport2);

            foreach (IConnection connection in new[] { disposedAfterSnapshot, closingDuringRead, withoutTransport, healthy1, healthy2 })
            {
                hub.RegisterConnection(connection);
            }

            closed = true;

            byte[] message = [1, 0, 2, 0];
#pragma warning disable NALIX_NET001
            Func<Task> broadcast = () => hub.BroadcastAsync(message);
#pragma warning restore NALIX_NET001

            await broadcast.Should().NotThrowAsync("a connection that closed after the snapshot is skipped, not a broadcast failure");
            _ = healthyTransport1.Received(1).SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
            _ = healthyTransport2.Received(1).SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            options.BroadcastBatchSize = previous;
        }
    }

    private sealed class InFlightTracker
    {
        private int _inFlight;
        private int _maxInFlight;
        private int _completed;

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public int Completed => Volatile.Read(ref _completed);

        public async ValueTask SendAsync()
        {
            int current = Interlocked.Increment(ref _inFlight);
            int max = Volatile.Read(ref _maxInFlight);
            while (current > max)
            {
                int seen = Interlocked.CompareExchange(ref _maxInFlight, current, max);
                if (seen == max)
                {
                    break;
                }

                max = seen;
            }

            await Task.Delay(20).ConfigureAwait(false);

            _ = Interlocked.Decrement(ref _inFlight);
            _ = Interlocked.Increment(ref _completed);
        }
    }

    private readonly struct TrackingSender : IConnectionSender<InFlightTracker>
    {
        public ValueTask SendAsync(IConnection connection, ref InFlightTracker state, CancellationToken ct) => state.SendAsync();
    }
}
