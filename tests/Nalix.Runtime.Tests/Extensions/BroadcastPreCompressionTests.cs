// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Options;
using Nalix.Environment.Configuration;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Extensions;

/// <summary>
/// A broadcast serializes the packet once and, when it is large enough, compresses it once before it is
/// handed to the hub, instead of compressing it again for every connection.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class BroadcastPreCompressionTests
{
    private const int PayloadSize = 4096;

    // LZ4 compresses at most one 256 KiB block; a larger payload has to be sent uncompressed.
    private const int AboveBlockLimitPayloadSize = 0x40000 + 1024;

    // A receiver refuses a compressed frame that inflates past CompressionOptions.MaxDecompressedSize. The limit is
    // set just under the LZ4 block size so the window it opens cannot touch the frames other tests compress.
    private const int ReducedMaxDecompressedSize = 0x40000 - 1024;
    private const int AboveMaxDecompressedPayloadSize = 0x40000 - 512;

    [Fact]
    public async Task BroadcastAsync_WithALargePacket_HandsACompressedFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await hub.BroadcastAsync(new LargePacket(), enableEncrypt: false);

        AssertCompressed(hub);
    }

    [Fact]
    public async Task MulticastAsync_WithALargePacket_HandsACompressedFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await hub.MulticastAsync(new EmptyGroups(), "room", new LargePacket(), enableEncrypt: false);

        AssertCompressed(hub);
    }

    [Fact]
    public async Task MulticastExceptAsync_WithALargePacket_HandsACompressedFrameToTheHub()
    {
        RecordingBroadcaster hub = new();
        using FakeConnection excluded = new();

        await hub.MulticastExceptAsync(new EmptyGroups(), "room", excluded, new LargePacket(), enableEncrypt: false);

        AssertCompressed(hub);
    }

    [Fact]
    public async Task BroadcastAsync_WithAPacketAboveTheLz4BlockLimit_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await hub.BroadcastAsync(new LargePacket(AboveBlockLimitPayloadSize), enableEncrypt: false);

        AssertRaw(hub, AboveBlockLimitPayloadSize);
    }

    [Fact]
    public async Task MulticastAsync_WithAPacketAboveTheLz4BlockLimit_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await hub.MulticastAsync(new EmptyGroups(), "room", new LargePacket(AboveBlockLimitPayloadSize), enableEncrypt: false);

        AssertRaw(hub, AboveBlockLimitPayloadSize);
    }

    [Fact]
    public async Task MulticastExceptAsync_WithAPacketAboveTheLz4BlockLimit_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();
        using FakeConnection excluded = new();

        await hub.MulticastExceptAsync(new EmptyGroups(), "room", excluded, new LargePacket(AboveBlockLimitPayloadSize), enableEncrypt: false);

        AssertRaw(hub, AboveBlockLimitPayloadSize);
    }

    [Fact]
    public async Task BroadcastAsync_WithAPacketAboveMaxDecompressedSize_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await WithReducedMaxDecompressedSize(() => hub.BroadcastAsync(new LargePacket(AboveMaxDecompressedPayloadSize), enableEncrypt: false));

        AssertRaw(hub, AboveMaxDecompressedPayloadSize);
    }

    [Fact]
    public async Task MulticastAsync_WithAPacketAboveMaxDecompressedSize_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await WithReducedMaxDecompressedSize(() => hub.MulticastAsync(new EmptyGroups(), "room", new LargePacket(AboveMaxDecompressedPayloadSize), enableEncrypt: false));

        AssertRaw(hub, AboveMaxDecompressedPayloadSize);
    }

    [Fact]
    public async Task MulticastExceptAsync_WithAPacketAboveMaxDecompressedSize_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();
        using FakeConnection excluded = new();

        await WithReducedMaxDecompressedSize(() => hub.MulticastExceptAsync(new EmptyGroups(), "room", excluded, new LargePacket(AboveMaxDecompressedPayloadSize), enableEncrypt: false));

        AssertRaw(hub, AboveMaxDecompressedPayloadSize);
    }

    [Fact]
    public async Task BroadcastAsync_WithAnIncompressiblePacket_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await hub.BroadcastAsync(new IncompressiblePacket(), enableEncrypt: false);

        AssertRaw(hub, PayloadSize);
        Assert.False(hub.EnableCompress);
    }

    [Fact]
    public async Task MulticastAsync_WithAnIncompressiblePacket_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();

        await hub.MulticastAsync(new EmptyGroups(), "room", new IncompressiblePacket(), enableEncrypt: false);

        AssertRaw(hub, PayloadSize);
        Assert.False(hub.EnableCompress);
    }

    [Fact]
    public async Task MulticastExceptAsync_WithAnIncompressiblePacket_HandsTheRawFrameToTheHub()
    {
        RecordingBroadcaster hub = new();
        using FakeConnection excluded = new();

        await hub.MulticastExceptAsync(new EmptyGroups(), "room", excluded, new IncompressiblePacket(), enableEncrypt: false);

        AssertRaw(hub, PayloadSize);
        Assert.False(hub.EnableCompress);
    }

    private static async Task WithReducedMaxDecompressedSize(Func<Task> send)
    {
        CompressionOptions options = ConfigurationManager.Instance.Get<CompressionOptions>();
        int saved = options.MaxDecompressedSize;
        options.MaxDecompressedSize = ReducedMaxDecompressedSize;

        try
        {
            await send();
        }
        finally
        {
            options.MaxDecompressedSize = saved;
        }
    }

    private static void AssertCompressed(RecordingBroadcaster hub)
    {
        Assert.Equal(1, hub.Calls);
        Assert.InRange(hub.FrameLength, 1, PayloadSize - 1);
    }

    private static void AssertRaw(RecordingBroadcaster hub, int payloadSize)
    {
        Assert.Equal(1, hub.Calls);
        Assert.Equal(PacketConstants.HeaderSize + payloadSize, hub.FrameLength);
    }

    /// <summary>A packet whose payload is all zeros, so it always compresses well.</summary>
    private sealed class LargePacket(int payloadSize = PayloadSize) : IPacket
    {
        public int Length => PacketConstants.HeaderSize + payloadSize;

        public PacketHeader Header { get; set; }

        public byte[] Serialize() => new byte[this.Length];

        public int Serialize(Span<byte> buffer)
        {
            buffer[..this.Length].Clear();
            return this.Length;
        }
    }

    /// <summary>A packet whose payload is random bytes, so LZ4 output is larger than the input.</summary>
    private sealed class IncompressiblePacket : IPacket
    {
        private static readonly byte[] s_payload = CreatePayload();

        public int Length => PacketConstants.HeaderSize + PayloadSize;

        public PacketHeader Header { get; set; }

        public byte[] Serialize()
        {
            byte[] buffer = new byte[this.Length];
            _ = this.Serialize(buffer);
            return buffer;
        }

        public int Serialize(Span<byte> buffer)
        {
            buffer[..PacketConstants.HeaderSize].Clear();
            s_payload.CopyTo(buffer[PacketConstants.HeaderSize..]);
            return this.Length;
        }

        private static byte[] CreatePayload()
        {
            byte[] payload = new byte[PayloadSize];
            new Random(1234).NextBytes(payload);
            return payload;
        }
    }

    /// <summary>Records the length of the frame the extension method passes on; it has no connections.</summary>
    private sealed class RecordingBroadcaster : IConnectionBroadcaster
    {
        public int Calls { get; private set; }

        public int FrameLength { get; private set; }

        public bool EnableCompress { get; private set; }

        public Task BroadcastAsync<TState, TSender>(TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.Record(state);

        public Task MulticastAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.Record(state);

        public Task MulticastExceptAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => this.Record(state);

        public Task BroadcastAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastAsync(IConnectionGroupRegistry groupProvider, string groupName, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastExceptAsync(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task BroadcastWhereAsync(ReadOnlyMemory<byte> message, Func<IConnection, bool> predicate, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private Task Record<TState>(TState state)
        {
            // The state type is private to the extension class; its RawLease field is the frame to send.
            IBufferLease frame = (IBufferLease)typeof(TState).GetField("RawLease")!.GetValue(state)!;
            this.Calls++;
            this.FrameLength = frame.Length;
            this.EnableCompress = (bool)typeof(TState).GetField("EnableCompress")!.GetValue(state)!;
            return Task.CompletedTask;
        }
    }

    private sealed class EmptyGroups : IConnectionGroupRegistry
    {
        public Task AddToGroupAsync(string groupName, IConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveFromGroupAsync(string groupName, IConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RemoveFromAllGroupsAsync(IConnection connection, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public IReadOnlyCollection<IConnection> GetGroupMembers(string groupName) => [];
    }
}
