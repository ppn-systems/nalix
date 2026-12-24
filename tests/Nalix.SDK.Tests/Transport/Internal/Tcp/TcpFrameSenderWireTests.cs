// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Transforms;
using Nalix.Environment.Fragments;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal.Tcp;

namespace Nalix.SDK.Tests.Transport.Internal.Tcp;

/// <summary>What the sender puts on a real socket, for every kind of source buffer.</summary>
public sealed class TcpFrameSenderWireTests
{
    public enum Source
    {
        Span,
        LeaseWithHeadroom,
        LeaseWithoutHeadroom,
    }

    [Theory]
    [InlineData(Source.Span, false)]
    [InlineData(Source.LeaseWithHeadroom, false)]
    [InlineData(Source.LeaseWithoutHeadroom, false)]
    [InlineData(Source.Span, true)]
    [InlineData(Source.LeaseWithHeadroom, true)]
    [InlineData(Source.LeaseWithoutHeadroom, true)]
    public async Task SendAsync_WhenFrameIsNotEncrypted_WritesTheLengthAndTheFrame(Source source, bool compress)
    {
        byte[] payload = Payload(2_000);
        byte[] expected = compress ? Compressed(payload) : payload;

        byte[] wire = await SendAsync(payload, source, compress, encrypt: false, expected.Length + 2);

        Assert.Equal(expected.Length + 2, BinaryPrimitives.ReadUInt16LittleEndian(wire));
        Assert.Equal(expected, wire[2..]);
    }

    [Theory]
    [InlineData(Source.Span, false)]
    [InlineData(Source.LeaseWithHeadroom, false)]
    [InlineData(Source.LeaseWithoutHeadroom, false)]
    [InlineData(Source.Span, true)]
    [InlineData(Source.LeaseWithHeadroom, true)]
    public async Task SendAsync_WhenFrameIsEncrypted_WritesAFrameThatDecryptsToThePayload(Source source, bool compress)
    {
        byte[] payload = Payload(2_000);

        byte[] wire = await SendAsync(payload, source, compress, encrypt: true, length: null);

        Assert.Equal(wire.Length, BinaryPrimitives.ReadUInt16LittleEndian(wire));
        IBufferLease current = BufferLease.CopyFrom(wire.AsSpan(2));
        using IBufferLease received = current;
        FramePipeline.ProcessInbound(ref current, Secret().AsSpan(), CipherSuiteType.Chacha20Poly1305, out _);
        using IBufferLease plain = current;
        Assert.Equal(payload[PacketConstants.HeaderSize..], plain.Span[PacketConstants.HeaderSize..].ToArray());
        Assert.Equal(payload.AsSpan(0, 2).ToArray(), plain.Span[..2].ToArray());
    }

    [Theory]
    [InlineData(Source.Span)]
    [InlineData(Source.LeaseWithHeadroom)]
    public async Task SendAsync_WhenFrameIsLargerThanAChunk_WritesItAsFragments(Source source)
    {
        byte[] payload = Payload(70_000);

        byte[] wire = await SendAsync(payload, source, compress: false, encrypt: false, 70_000 + (3 * (2 + FragmentHeader.WireSize)));

        int offset = 0;
        for (int i = 0; i < 3; i++)
        {
            int chunk = Math.Min(32_000, payload.Length - (i * 32_000));
            byte[] expected = new byte[2 + FragmentHeader.WireSize + chunk];
            BinaryPrimitives.WriteUInt16LittleEndian(expected, (ushort)expected.Length);
            FragmentHeader header = FragmentHeader.ReadFrom(wire.AsSpan(offset + 2));
            new FragmentHeader(header.StreamId, (ushort)i, 3, i == 2).WriteTo(expected.AsSpan(2));
            payload.AsSpan(i * 32_000, chunk).CopyTo(expected.AsSpan(2 + FragmentHeader.WireSize));

            Assert.Equal(expected, wire.AsSpan(offset, expected.Length).ToArray());
            offset += expected.Length;
        }
    }

    [Fact]
    public async Task SendAsync_WhenTheLeaseHasHeadroom_SendsItInPlace()
    {
        byte[] payload = Payload(100);
        BufferLease lease = Lease(payload, BufferLease.TransportHeadroom);
        lease.Retain();
        using Pair pair = await Pair.ConnectAsync();
        using TcpFrameSender sender = new(() => pair.Client, Options(compress: false), new SessionState(), static (_, _) => { });

        Assert.True(await sender.SendAsync(lease, encrypt: false, TestContext.Current.CancellationToken));

        Assert.True(lease.TryGetSegmentWithHeader(BufferLease.TransportHeadroom, out ArraySegment<byte> frame));
        Assert.Equal(102, BinaryPrimitives.ReadUInt16LittleEndian(frame));
        lease.Dispose();
    }

    private static TransportOptions Options(bool compress)
        => new() { CompressionEnabled = compress, CompressionThreshold = 512, Algorithm = CipherSuiteType.Chacha20Poly1305 };

    private static Bytes32 Secret()
    {
        byte[] key = new byte[32];
        key.AsSpan().Fill(7);
        return new Bytes32(key);
    }

    // A header with an opcode and no flags, then a body LZ4 can shrink.
    private static byte[] Payload(int length)
    {
        byte[] payload = new byte[length];
        payload[0] = 0x34;
        payload[1] = 0x12;
        for (int i = PacketConstants.HeaderSize; i < length; i++)
        {
            payload[i] = (byte)(i % 13);
        }

        return payload;
    }

    private static byte[] Compressed(byte[] payload)
    {
        using BufferLease original = BufferLease.CopyFrom(payload);
        IBufferLease current = original;
        FramePipeline.ProcessOutbound(ref current, true, 512, false, default, null, CipherSuiteType.None);
        Assert.NotSame(original, current);
        using IBufferLease compressed = current;
        return compressed.Span.ToArray();
    }

    private static BufferLease Lease(byte[] payload, int headroom)
    {
        BufferLease lease = BufferLease.Rent(payload.Length, zeroOnDispose: false, headroom);
        payload.CopyTo(lease.SpanFull);
        lease.CommitLength(payload.Length);
        return lease;
    }

    // Reads exactly the expected bytes; without a length, one frame.
    private static async Task<byte[]> SendAsync(byte[] payload, Source source, bool compress, bool encrypt, int? length)
    {
        using Pair pair = await Pair.ConnectAsync();
        SessionState state = new() { Secret = Secret() };
        using TcpFrameSender sender = new(() => pair.Client, Options(compress), state, static (_, _) => { });
        CancellationToken ct = TestContext.Current.CancellationToken;

        Task<bool> send = source == Source.Span
            ? sender.SendAsync(payload.AsMemory(), encrypt, ct)
            : sender.SendAsync(Lease(payload, source == Source.LeaseWithHeadroom ? BufferLease.TransportHeadroom : 0), encrypt, ct);

        using NetworkStream stream = new(pair.Server);
        byte[] wire = new byte[length ?? 2];
        await stream.ReadExactlyAsync(wire, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        if (length is null)
        {
            Array.Resize(ref wire, BinaryPrimitives.ReadUInt16LittleEndian(wire));
            await stream.ReadExactlyAsync(wire.AsMemory(2), ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        }

        Assert.True(await send);
        Assert.Equal(0, pair.Server.Available);
        return wire;
    }

    private sealed class Pair(Socket client, Socket server) : IDisposable
    {
        public Socket Client => client;

        public Socket Server => server;

        public static async Task<Pair> ConnectAsync()
        {
            using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen();
            Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(listener.LocalEndPoint!);
            return new Pair(client, await listener.AcceptAsync());
        }

        public void Dispose()
        {
            client.Dispose();
            server.Dispose();
        }
    }
}
