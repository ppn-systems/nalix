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
