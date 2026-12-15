// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.LZ4;
using Nalix.Codec.Options;
using Nalix.Codec.Transforms;
using Nalix.Environment.Configuration;
using Nalix.Environment.Extensions;
using Nalix.Environment.Memory;
using Xunit;

namespace Nalix.Codec.Tests.Transforms;

/// <summary>
/// A frame whose payload is larger than <see cref="CompressionOptions.MaxDecompressedSize"/> must not be sent
/// compressed: a receiver with the same options rejects any compressed frame that inflates past that limit.
/// The options and the adaptive compression state are process-wide, so these tests run alone.
/// </summary>
[Collection(TestCollections.CompressionStats)]
public sealed class FramePipelineMaxDecompressedSizeTests : IDisposable
{
    private const ushort Op = 0x6B01;
    private const int Limit = 4096;

    private readonly CompressionOptions _options = ConfigurationManager.Instance.Get<CompressionOptions>();
    private readonly int _savedMaxDecompressedSize;

    public FramePipelineMaxDecompressedSizeTests()
    {
        _savedMaxDecompressedSize = _options.MaxDecompressedSize;
        _options.MaxDecompressedSize = Limit;
        AdaptiveCompression.Reset();
    }

    public void Dispose()
    {
        _options.MaxDecompressedSize = _savedMaxDecompressedSize;
        AdaptiveCompression.Reset();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessOutbound_PayloadLargerThanMaxDecompressedSize_RoundTripsThroughProcessInbound(bool encrypt)
    {
        byte[] key = CreateKey();
        CipherSuiteType suite = encrypt ? CipherSuiteType.Chacha20Poly1305 : CipherSuiteType.None;
        byte[] payload = new byte[Limit * 4];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i / 64);
        }

        BufferLease original = BufferLease.Rent(FrameTransformer.Offset + payload.Length);
        original.CommitLength(FrameTransformer.Offset + payload.Length);
        original.Span[..FrameTransformer.Offset].Clear();
        original.Span.AsHeaderRef() = new PacketHeader { OpCode = Op, Flags = PacketFlags.NONE };
        payload.CopyTo(original.Span[FrameTransformer.Offset..]);

        IBufferLease outbound = original;
        FramePipeline.ProcessOutbound(ref outbound, true, 1, encrypt, key, encrypt ? 5u : null, suite);

        IBufferLease inbound = outbound;
        bool accepted = FramePipeline.TryProcessInbound(ref inbound, key, suite, out _);

        try
        {
            Assert.True(accepted, "the receiver must be able to read a frame its own options allowed the sender to produce");
            Assert.Equal(payload, inbound.Span[FrameTransformer.Offset..].ToArray());
        }
        finally
        {
            if (!ReferenceEquals(inbound, outbound))
            {
                inbound.Dispose();
            }

            if (!ReferenceEquals(outbound, original))
            {
                outbound.Dispose();
            }

            original.Dispose();
        }
    }

    [Fact]
    public void TryGetDecompressedLength_WhenOriginalLengthExceedsMaxDecompressedSize_ReturnsFalse()
    {
        // A well-formed block header within the LZ4 block limit, but larger than the configured limit.
        byte[] block = new byte[LZ4BlockHeader.Size + 256];
        BitConverter.GetBytes(Limit * 2).CopyTo(block, 0);
        BitConverter.GetBytes(block.Length).CopyTo(block, 4);

        Assert.False(FrameTransformer.TryGetDecompressedLength(block, out int length));
        Assert.Equal(0, length);
    }

    private static byte[] CreateKey()
    {
        byte[] key = new byte[32];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)((i * 11) + 3);
        }

        return key;
    }
}
