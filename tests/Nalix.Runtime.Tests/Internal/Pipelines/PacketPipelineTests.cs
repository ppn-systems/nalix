// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Environment.Memory;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Internal.Pipelines;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Pipelines;

/// <summary>
/// <see cref="PacketPipeline.Serialize"/> rents the frame before the packet writes into it: when the packet throws,
/// the caller never receives the lease, so the pipeline itself must give the buffer back to the pool.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PacketPipelineTests : IDisposable
{
    // A packet length no other test serializes, so the tracking pool sees only the frames of these tests.
    private const int PacketLength = 50_021;
    private const int RentedLength = PacketLength + BufferLease.TransportHeadroom;

    private readonly TrackingPool _pool = new(RentedLength);

    public PacketPipelineTests() => BufferLease.ByteArrayPool.Configure(_pool);

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new SharedPool());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenThePacketThrows_ReturnsTheRentedBufferOnce(bool zeroOnDispose)
    {
        _ = Assert.Throws<InvalidOperationException>(() => PacketPipeline.Serialize(new ThrowingPacket(), zeroOnDispose));

        byte[] buffer = Assert.Single(_pool.Rented);
        Assert.Equal(1, _pool.Returns(buffer));
    }

    [Fact]
    public async Task BroadcastAsync_WhenThePacketThrows_ReturnsTheScrubbedBufferWithoutCallingTheHub()
    {
        NoConnectionsBroadcaster hub = new();

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => hub.BroadcastAsync(new ThrowingPacket(), enableEncrypt: true));

        Assert.Equal(0, hub.Calls);
        byte[] buffer = Assert.Single(_pool.Rented);
        Assert.Equal(1, _pool.Returns(buffer));
        // An encrypted broadcast serializes plaintext: what the packet wrote before it failed must not reach the pool.
        Assert.All(buffer, static b => Assert.Equal(0, b));
    }

    /// <summary>Writes part of its payload, as a serializer does before it meets an unserializable member, then throws.</summary>
    private sealed class ThrowingPacket : IPacket
    {
        public int Length => PacketLength;

        public PacketHeader Header { get; set; }

        public byte[] Serialize() => throw new NotSupportedException();

        public int Serialize(Span<byte> buffer)
        {
            buffer[..PacketConstants.HeaderSize].Fill(0xAB);
            throw new InvalidOperationException("serialize failed");
        }
    }

    /// <summary>A hub with no connections that counts how often a frame was handed to it.</summary>
    private sealed class NoConnectionsBroadcaster : IConnectionBroadcaster
    {
        public int Calls { get; private set; }

        public Task BroadcastAsync<TState, TSender>(TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.Record();

        public Task MulticastAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.Record();

        public Task MulticastExceptAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.Record();

        public Task BroadcastAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastAsync(IConnectionGroupRegistry groupProvider, string groupName, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastExceptAsync(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task BroadcastWhereAsync(ReadOnlyMemory<byte> message, Func<IConnection, bool> predicate, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private Task Record()
        {
            this.Calls++;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Hands out fresh arrays of the tracked length (so no other renter can ever hold them) and counts their returns;
    /// every other length goes to the shared pool.
    /// </summary>
    private sealed class TrackingPool(int trackedLength) : IBufferPoolManager
    {
        private readonly ConcurrentDictionary<byte[], int> _returns = new(ReferenceEqualityComparer.Instance);

        public List<byte[]> Rented { get; } = [];

        public int Returns(byte[] buffer) => _returns.TryGetValue(buffer, out int count) ? count : 0;

        public byte[] Rent(int minimumLength = 256)
        {
            if (minimumLength != trackedLength)
            {
                return ArrayPool<byte>.Shared.Rent(minimumLength);
            }

            byte[] buffer = new byte[minimumLength];
            lock (this.Rented)
            {
                this.Rented.Add(buffer);
            }

            return buffer;
        }

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is null)
            {
                return;
            }

            if (array.Length == trackedLength)
            {
                _ = _returns.AddOrUpdate(array, 1, static (_, count) => count + 1);
                return;
            }

            ArrayPool<byte>.Shared.Return(array, arrayClear);
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
        {
        }
    }

    /// <summary>The default backend, restored after each test.</summary>
    private sealed class SharedPool : IBufferPoolManager
    {
        public byte[] Rent(int minimumLength = 256) => ArrayPool<byte>.Shared.Rent(minimumLength);

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is not null)
            {
                ArrayPool<byte>.Shared.Return(array, arrayClear);
            }
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
        {
        }
    }
}
