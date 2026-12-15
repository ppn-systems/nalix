// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Collections.Generic;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Serialization;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization.Formatters.Collections;

public sealed class ListFormatterTests
{
    [Fact]
    public void Serialize_DecimalList_WritesEachElementInTheSingleValueWireFormat()
    {
        List<decimal> values = [1.5m, -123456.78901234m];

        byte[] bytes = LiteSerializer.Serialize(values);

        Assert.Equal([.. BitConverter.GetBytes(values.Count), .. SingleValueBytes(values[0]), .. SingleValueBytes(values[1])], bytes);
    }

    [Fact]
    public void Deserialize_DecimalListWithInvalidFlags_ThrowsSerializationFailureException()
    {
        byte[] payload = InvalidDecimalPayload();

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<List<decimal>>(payload, out _));
    }

    [Fact]
    public void Fill_DecimalListWithInvalidFlags_ThrowsSerializationFailureException()
    {
        byte[] payload = InvalidDecimalPayload();
        List<decimal> target = [];

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Fill(payload, ref target));
    }

    [Fact]
    public void Deserialize_BoolListWithNonCanonicalTrueBytes_ReadsEachAsTrue()
    {
        byte[] payload = [.. BitConverter.GetBytes(3), 0, 2, 0xFF];

        List<bool> values = LiteSerializer.Deserialize<List<bool>>(payload, out _)!;

        Assert.Equal([false, true, true], values);
    }

    [Fact]
    public void Fill_BoolListWithNonCanonicalTrueBytes_ReadsEachAsTrue()
    {
        byte[] payload = [.. BitConverter.GetBytes(3), 0, 2, 0xFF];
        List<bool> target = [true];

        _ = LiteSerializer.Fill(payload, ref target);

        Assert.Equal([false, true, true], target);
    }

    [Fact]
    public void Deserialize_DateTimeOffsetListWithOutOfRangeOffset_ThrowsSerializationFailureException()
    {
        byte[] payload = new byte[sizeof(int) + 16];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 1);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4, 8), new DateTime(2026, 1, 1).Ticks);
        BinaryPrimitives.WriteInt16LittleEndian(payload.AsSpan(12, 2), 999);

        _ = Assert.Throws<SerializationFailureException>(() => LiteSerializer.Deserialize<List<DateTimeOffset>>(payload, out _));
    }

    [Fact]
    public void RoundTrip_DecimalAndDateTimeOffsetLists_PreservesValues()
    {
        List<decimal> decimals = [0m, 1.5m, decimal.MinValue, decimal.MaxValue];
        List<DateTimeOffset> offsets = [DateTimeOffset.MinValue, new(2026, 6, 15, 10, 30, 45, TimeSpan.FromHours(-9)), DateTimeOffset.MaxValue];
        List<decimal> filled = [42m];

        _ = LiteSerializer.Fill(LiteSerializer.Serialize(decimals), ref filled);

        Assert.Equal(decimals, LiteSerializer.Deserialize<List<decimal>>(LiteSerializer.Serialize(decimals), out _));
        Assert.Equal(decimals, filled);
        Assert.Equal(offsets, LiteSerializer.Deserialize<List<DateTimeOffset>>(LiteSerializer.Serialize(offsets), out _));
    }

    private static byte[] InvalidDecimalPayload()
    {
        byte[] payload = new byte[sizeof(int) + 16];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 1);
        payload.AsSpan(sizeof(int)).Fill(0x7F);
        return payload;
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
