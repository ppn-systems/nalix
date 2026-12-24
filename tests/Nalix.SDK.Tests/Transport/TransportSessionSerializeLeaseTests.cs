// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal.Tcp;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

/// <summary>
/// A packet whose serialization fails must not leak the buffer the session rented for it: no sender
/// ever takes ownership of that lease, so the session itself has to return it.
/// </summary>
public sealed class TransportSessionSerializeLeaseTests : IDisposable
{
    // An odd size nothing else in the process rents, so only this packet's buffer is tracked.
    private const int PacketLength = 1237;

    private readonly TrackingPool _pool = new();

    public TransportSessionSerializeLeaseTests() => BufferLease.ByteArrayPool.Configure(_pool);

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new SharedPool());

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SendAsync_WhenPacketSerializationThrows_ReturnsTheRentedBuffer(bool webSocket, bool sendThenSwitch)
    {
        using TransportSession session = webSocket
            ? new WebSocketSession(new TransportOptions())
            : new TcpSession(new TransportOptions());
        ThrowingPacket packet = new();

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() => sendThenSwitch
            ? session.SendThenSwitchAsync(packet, static () => { }, CancellationToken.None)
            : session.SendAsync(packet, encrypt: false, CancellationToken.None));

        Assert.Same(ThrowingPacket.Error, error);
        _ = Assert.Single(_pool.Rented);
        Assert.Empty(_pool.Outstanding);
    }

    [Fact]
    public async Task SendAsync_WhenPayloadIsPlaintext_CopiesItIntoOneBuffer()
    {
        using Socket unconnected = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using TcpFrameSender sender = new(() => unconnected, new TransportOptions { CompressionEnabled = false }, new SessionState(), static (_, _) => { });

        _pool.TrackBareLength = true;

        _ = await sender.SendAsync(new byte[PacketLength], encrypt: false, TestContext.Current.CancellationToken);

        _ = Assert.Single(_pool.Rented);
        Assert.Empty(_pool.Outstanding);
    }

    [Theory]
    [InlineData(32_768, false)]
    [InlineData(-1, true)]
    public async Task SendAsync_WhenPayloadIsCopied_RentsHeadroomOnlyForASingleFrame(int length, bool singleFrame)
    {
        using Socket unconnected = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using TcpFrameSender sender = new(() => unconnected, new TransportOptions { CompressionEnabled = false }, new SessionState(), static (_, _) => { });
        int size = length < 0 ? ConfigurationManager.Instance.Get<FragmentOptions>().MaxChunkSize - 1 : length;

        _ = await sender.SendAsync(new byte[size], encrypt: false, TestContext.Current.CancellationToken);

        Assert.Contains(singleFrame ? size + BufferLease.TransportHeadroom : size, _pool.RentSizes);
        Assert.DoesNotContain(singleFrame ? size : size + BufferLease.TransportHeadroom, _pool.RentSizes);
    }

    [Fact]
    public void SerializeToLease_WhenPacketSerializes_ReturnsLeaseHoldingThePacket()
    {
        using BufferLease lease = TransportSession.SerializeToLease(new FixedPacket());

        Assert.Equal(new byte[] { 1, 2, 3 }, lease.Span.ToArray());
    }

    private sealed class ThrowingPacket : IPacket
    {
        public static readonly InvalidOperationException Error = new("serialize failed");

        public PacketHeader Header { get; set; }

        public int Length => PacketLength;

        public byte[] Serialize() => throw Error;

        public int Serialize(Span<byte> buffer) => throw Error;
    }

    private sealed class FixedPacket : IPacket
    {
        public PacketHeader Header { get; set; }

        public int Length => 3;

        public byte[] Serialize() => [1, 2, 3];

        public int Serialize(Span<byte> buffer)
        {
            buffer[0] = 1;
            buffer[1] = 2;
            buffer[2] = 3;
            return 3;
        }
    }

    private sealed class TrackingPool : IBufferPoolManager
    {
        /// <summary>Also tracks a rent without headroom, which a copy made before the headroom one would be.</summary>
        public bool TrackBareLength { get; set; }

        public ConcurrentQueue<int> RentSizes { get; } = new();

        public ConcurrentDictionary<byte[], byte> Rented { get; } = new(ReferenceEqualityComparer.Instance);

        public ConcurrentDictionary<byte[], byte> Outstanding { get; } = new(ReferenceEqualityComparer.Instance);

        public byte[] Rent(int minimumLength = 256)
        {
            byte[] array = ArrayPool<byte>.Shared.Rent(minimumLength);
            this.RentSizes.Enqueue(minimumLength);
            if (minimumLength == PacketLength + BufferLease.TransportHeadroom || (this.TrackBareLength && minimumLength == PacketLength))
            {
                _ = this.Rented.TryAdd(array, 0);
                _ = this.Outstanding.TryAdd(array, 0);
            }

            return array;
        }

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is null)
            {
                return;
            }

            _ = this.Outstanding.TryRemove(array, out _);
            ArrayPool<byte>.Shared.Return(array, arrayClear);
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer) { }
    }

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

        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer) { }
    }
}
