// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.Environment.Time;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.GlobalClock)]
public sealed class TimeSyncExtensionsOffsetTests
{
    private const double ServerAheadMs = 1_000;
    private const double ToleranceMs = 5;

    public TimeSyncExtensionsOffsetTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task SyncTimeAsync_RepeatedAgainstServerAhead_ReportsAdjustmentAppliedToClock()
    {
        using AheadServerSession session = new();
        session.Options.TimeSyncEnabled = true;

        Clock.ResetSynchronization();
        try
        {
            (_, double firstAdjustedMs) = await session.SyncTimeAsync(timeoutMs: 5_000);
            double offsetAfterFirstMs = Clock.SynchronizationOffsetMilliseconds;

            (_, double secondAdjustedMs) = await session.SyncTimeAsync(timeoutMs: 5_000);
            double offsetAfterSecondMs = Clock.SynchronizationOffsetMilliseconds;

            Assert.InRange(firstAdjustedMs, offsetAfterFirstMs - ToleranceMs, offsetAfterFirstMs + ToleranceMs);

            double appliedBySecondMs = offsetAfterSecondMs - offsetAfterFirstMs;
            Assert.True(appliedBySecondMs > 0, $"Expected the second sync to move the clock forward, moved {appliedBySecondMs} ms.");
            Assert.InRange(secondAdjustedMs, appliedBySecondMs - ToleranceMs, appliedBySecondMs + ToleranceMs);

            Assert.InRange(session.Options.TimeOffsetMs, offsetAfterSecondMs - ToleranceMs, offsetAfterSecondMs + ToleranceMs);
        }
        finally
        {
            Clock.ResetSynchronization();
        }
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(long.MaxValue)]
    public async Task SyncTimeAsync_WhenServerTimestampIsOutsideClockRange_ThrowsNetworkExceptionWithoutAdjustingClock(long serverTimestamp)
    {
        using AheadServerSession session = new(() => serverTimestamp);
        session.Options.TimeSyncEnabled = true;

        Clock.ResetSynchronization();
        try
        {
            NetworkException ex = await Assert.ThrowsAsync<NetworkException>(async () => await session.SyncTimeAsync(timeoutMs: 5_000));

            Assert.IsType<ArgumentException>(ex.InnerException);
            Assert.Equal(0d, Clock.SynchronizationOffsetMilliseconds);
            Assert.Equal(0d, session.Options.TimeOffsetMs);
        }
        finally
        {
            Clock.ResetSynchronization();
        }
    }

    /// <summary>A session that answers every time-sync request with a server clock running ahead of real time.</summary>
    private sealed class AheadServerSession(Func<long>? serverTimestamp = null) : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

#pragma warning disable CS0067
        public override event EventHandler? OnConnected;
        public override event EventHandler<Exception>? OnDisconnected;
        public override event EventHandler<Exception>? OnError;
#pragma warning restore CS0067
        public override event EventHandler<IBufferLease>? OnMessageReceived;

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
        {
            if (packet is TimeSync { Type: ControlType.TIMESYNCREQUEST } request)
            {
                using TimeSync response = new();
                response.Initialize(ControlType.TIMESYNCRESPONSE, request.SequenceId);

                // Independent of Clock, so the server stays ahead of real time whatever offset Clock has applied.
                response.Timestamp = serverTimestamp?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)ServerAheadMs;

                using BufferLease lease = BufferLease.CopyFrom(response.Serialize());
                OnMessageReceived?.Invoke(this, lease);
            }

            return Task.CompletedTask;
        }

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
            => this.SendAsync(packet, ct);

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }
}
