// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Serialization;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization.Formatters.Collections;

public sealed class ArrayFormatterTests
{
    [Fact]
    public void Serialize_DecimalArray_WritesEachElementInTheSingleValueWireFormat()
    {
        decimal[] values = [1.5m, -123456.78901234m];

        byte[] bytes = LiteSerializer.Serialize(values);

        Assert.Equal([.. BitConverter.GetBytes(values.Length), .. SingleValueBytes(values[0]), .. SingleValueBytes(values[1])], bytes);
    }

    [Fact]
    public void Serialize_DateTimeOffsetArray_WritesEachElementInTheSingleValueWireFormat()
    {
        DateTimeOffset[] values = [new(2026, 6, 15, 10, 30, 45, TimeSpan.FromHours(7))];

        byte[] bytes = LiteSerializer.Serialize(values);

        Assert.Equal([.. BitConverter.GetBytes(values.Length), .. SingleValueBytes(values[0])], bytes);
    }

    [Fact]
    public void Deserialize_DecimalArrayWithInvalidFlags_ThrowsSerializationFailureException()
    {
        byte[] payload = new byte[sizeof(int) + 16];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 1);
        payload.AsSpan(sizeof(int)).Fill(0x7F);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<decimal[]>(payload, out _));
    }

    [Fact]
    public void Deserialize_BoolArrayWithNonCanonicalTrueBytes_ReadsEachAsTrue()
    {
        byte[] payload = [.. BitConverter.GetBytes(3), 0, 2, 0xFF];

        bool[] values = LiteSerializer.Deserialize<bool[]>(payload, out _)!;

        Assert.Equal([false, true, true], values);
    }

    [Fact]
    public void Deserialize_DateTimeOffsetArrayWithOutOfRangeOffset_ThrowsSerializationFailureException()
    {
        byte[] payload = new byte[sizeof(int) + 16];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 1);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4, 8), new DateTime(2026, 1, 1).Ticks);
        BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(12, 2), 999);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<DateTimeOffset[]>(payload, out _));
    }

    [Fact]
    public void RoundTrip_DecimalAndDateTimeOffsetArrays_PreservesValues()
    {
        decimal[] decimals = [0m, 1.5m, decimal.MinValue, decimal.MaxValue, -0.0000000000000000000000000001m];
        DateTimeOffset[] offsets = [DateTimeOffset.MinValue, new(2026, 6, 15, 10, 30, 45, TimeSpan.FromMinutes(-150)), DateTimeOffset.MaxValue];

        Assert.Equal(decimals, LiteSerializer.Deserialize<decimal[]>(LiteSerializer.Serialize(decimals), out _));
        Assert.Equal(offsets, LiteSerializer.Deserialize<DateTimeOffset[]>(LiteSerializer.Serialize(offsets), out _));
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
