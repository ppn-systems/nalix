// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Codec.Serialization;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Tests.Primitives;

public sealed class BlobIdTests
{
    [Fact]
    public void Ctor_WithBytes32_RoundTripsSpanHexAndComparison()
    {
        byte[] raw = new byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(i + 1);
        }

        Bytes32 bytes32 = new(raw);
        BlobId idFromStruct = new(bytes32);
        BlobId idFromBytes = BlobId.FromBytes(raw);
        BlobId idExplicit = (BlobId)bytes32;
        Bytes32 implicitBack = idFromStruct;

        Assert.False(idFromStruct.IsEmpty);
        Assert.True(BlobId.Empty.IsEmpty);
        Assert.Equal(idFromBytes, idFromStruct);
        Assert.Equal(idExplicit, idFromStruct);
        Assert.Equal(bytes32, idFromStruct.Value);
        Assert.Equal(bytes32, idFromStruct.ToBytes32());
        Assert.Equal(bytes32, implicitBack);
        Assert.True(idFromStruct.AsSpan().SequenceEqual(raw));

        string hex = idFromStruct.ToHexString();
        Assert.Equal(64, hex.Length);
        Assert.True(BlobId.TryParse(hex, out BlobId parsed));
        Assert.Equal(idFromStruct, parsed);
        Assert.Equal(idFromStruct, BlobId.Parse(hex));

        byte[] written = new byte[Bytes32.Size];
        Assert.True(idFromStruct.TryWriteBytes(written));
        Assert.True(written.AsSpan().SequenceEqual(raw));

        BlobId smaller = new(new Bytes32(new byte[Bytes32.Size]));
        Assert.True(smaller < idFromStruct);
    }

    [Fact]
    public void Serialize_WithLiteSerializer_RoundTripsExactBytes()
    {
        byte[] raw = new byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(0xA0 + i);
        }

        BlobId original = new(new Bytes32(raw));
        byte[] wire = LiteSerializer.Serialize(original);

        Assert.Equal(Bytes32.Size, wire.Length);
        Assert.True(wire.AsSpan().SequenceEqual(raw));

        BlobId decoded = default;
        int consumed = LiteSerializer.Deserialize(wire, ref decoded);

        Assert.Equal(Bytes32.Size, consumed);
        Assert.Equal(original, decoded);
    }

    [Fact]
    public void FromBytes_WhenLengthIsNot32_ThrowsArgumentException()
    {
        byte[] shortBuf = new byte[16];
        _ = Assert.Throws<ArgumentException>(() => _ = BlobId.FromBytes(shortBuf));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-hex")]
    [InlineData("001122")]
    public void TryParse_WithInvalidHexStrings_ReturnsFalse(string invalid)
    {
        Assert.False(BlobId.TryParse(invalid, out BlobId parsed));
        Assert.True(parsed.IsEmpty);
    }

    [Fact]
    public void TryWriteBytes_WhenDestinationIsTooShort_ReturnsFalse()
    {
        byte[] raw = new byte[Bytes32.Size];
        raw[0] = 0x5A;
        BlobId id = BlobId.FromBytes(raw);
        byte[] shortDest = new byte[31];

        Assert.False(id.TryWriteBytes(shortDest));
    }
}
