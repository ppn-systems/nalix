// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Serialization;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization.Formatters.Primitives;

public sealed class MemoryFormatterTests
{
    [Fact]
    public void Serialize_DecimalMemory_WritesEachElementInTheSingleValueWireFormat()
    {
        decimal[] values = [1.5m, -123456.78901234m];

        byte[] bytes = LiteSerializer.Serialize(new Memory<decimal>(values));

        Assert.Equal([.. BitConverter.GetBytes(values.Length), .. SingleValueBytes(values[0]), .. SingleValueBytes(values[1])], bytes);
    }

    [Fact]
    public void Deserialize_DecimalMemoryWithInvalidFlags_ThrowsSerializationFailureException()
    {
        byte[] payload = new byte[sizeof(int) + 16];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 1);
        payload.AsSpan(sizeof(int)).Fill(0x7F);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<Memory<decimal>>(payload, out _));
    }

    [Fact]
    public void Deserialize_BoolMemoryWithNonCanonicalTrueBytes_ReadsEachAsTrue()
    {
        byte[] payload = [.. BitConverter.GetBytes(3), 0, 2, 0xFF];

        Memory<bool> values = LiteSerializer.Deserialize<Memory<bool>>(payload, out _);

        Assert.Equal([false, true, true], values.ToArray());
    }

    [Fact]
    public void Deserialize_DateTimeOffsetReadOnlyMemoryWithOutOfRangeOffset_ThrowsSerializationFailureException()
    {
        byte[] payload = new byte[sizeof(int) + 16];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 1);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4, 8), new DateTime(2026, 1, 1).Ticks);
        BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(12, 2), 999);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<ReadOnlyMemory<DateTimeOffset>>(payload, out _));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(int.MinValue)]
    public void Deserialize_WithNegativeLengthOtherThanNullSentinel_ThrowsSerializationFailureException(int length)
    {
        byte[] payload = BitConverter.GetBytes(length);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<Memory<int>>(payload, out _));
        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<ReadOnlyMemory<byte>>(payload, out _));
    }

    [Fact]
    public void Deserialize_WithNullSentinelLength_ReturnsEmptyMemory()
    {
        // A null array is written as the sentinel; Memory has no null, so it reads back as empty.
        byte[] payload = LiteSerializer.Serialize<int[]?>(null);

        Memory<int> values = LiteSerializer.Deserialize<Memory<int>>(payload, out int read);

        Assert.True(values.IsEmpty);
        Assert.Equal(sizeof(int), read);
    }

    [Fact]
    public void RoundTrip_DecimalAndDateTimeOffsetMemory_PreservesValues()
    {
        decimal[] decimals = [0m, 1.5m, decimal.MinValue, decimal.MaxValue];
        DateTimeOffset[] offsets = [DateTimeOffset.MinValue, new(2026, 6, 15, 10, 30, 45, TimeSpan.FromHours(14)), DateTimeOffset.MaxValue];

        Memory<decimal> decimalsBack = LiteSerializer.Deserialize<Memory<decimal>>(LiteSerializer.Serialize(new Memory<decimal>(decimals)), out _);
        ReadOnlyMemory<DateTimeOffset> offsetsBack = LiteSerializer.Deserialize<ReadOnlyMemory<DateTimeOffset>>(LiteSerializer.Serialize(new ReadOnlyMemory<DateTimeOffset>(offsets)), out _);

        Assert.Equal(decimals, decimalsBack.ToArray());
        Assert.Equal(offsets, offsetsBack.ToArray());
    }

    private static byte[] SingleValueBytes<T>(T value)
    {
        DataWriter writer = new(32);
        try
        {
            FormatterProvider.Get<T>().Serialize(ref writer, value);
            return writer.ToArray();
        }
        finally
        {
            writer.Dispose();
        }
    }
}
