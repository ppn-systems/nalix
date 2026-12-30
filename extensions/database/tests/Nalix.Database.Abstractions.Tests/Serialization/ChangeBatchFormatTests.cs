// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Abstractions.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Tests.Serialization;

public sealed class ChangeBatchFormatTests
{
    [Fact]
    public void WriteEntry_WithReadEntry_RoundTripsEntries()
    {
        TestPlayerRow row = new() { Id = 5UL, Username = "charlie", ZoneId = 3U };
        int rowLen = TestPlayerRow.GetSerializedSize(in row);
        byte[] buffer = new byte[ChangeBatchFormat.EntryHeaderSize + rowLen];

        DataWriter writer = new(buffer);
        try
        {
            ChangeBatchFormat.WriteEntryHeader(ref writer, TestPlayerRow.Schema.Id, ChangeAction.Insert, rowLen);
            TestPlayerRow.Write(ref writer, in row);
        }
        finally
        {
            writer.Dispose();
        }

        DataReader reader = new(buffer);
        Assert.True(ChangeBatchFormat.TryReadEntrySpan(
            ref reader,
            buffer,
            out TableId tableId,
            out ChangeAction action,
            out ReadOnlySpan<byte> rowBytes));

        Assert.Equal(TestPlayerRow.Schema.Id, tableId);
        Assert.Equal(ChangeAction.Insert, action);

        DataReader rowReader = new(rowBytes);
        TestPlayerRow decoded = TestPlayerRow.Read(ref rowReader);
        Assert.Equal(row.Id, decoded.Id);
        Assert.Equal(row.Username, decoded.Username);

        Assert.False(ChangeBatchFormat.TryReadEntrySpan(ref reader, buffer, out _, out _, out _));
    }

    [Fact]
    public void ReadCompatible_AcrossAllNumericWideningsAndNullables_PreservesExactValues()
    {
        byte[] buffer = new byte[256];
        using DataWriter writer = new(buffer);
        writer.Write((byte)42);
        writer.Write((sbyte)-17);
        writer.Write((short)-1234);
        writer.Write((ushort)50000);
        writer.Write(-1_000_000);
        writer.Write(3_000_000_000U);
        writer.Write(12.5F);
        writer.Write((byte)0);
        writer.Write((byte)1);
        writer.Write((short)321);

        DataReader reader = new(buffer.AsSpan(0, writer.WrittenCount));
        Assert.Equal((short)42, ChangeBatchFormat.ReadInt16Compatible(ref reader, ColumnDataType.Byte, false));
        Assert.Equal(-17, ChangeBatchFormat.ReadInt32Compatible(ref reader, ColumnDataType.SByte, false));
        Assert.Equal(-1234L, ChangeBatchFormat.ReadInt64Compatible(ref reader, ColumnDataType.Int16, false));
        Assert.Equal(50000UL, ChangeBatchFormat.ReadUInt64Compatible(ref reader, ColumnDataType.UInt16, false));
        Assert.Equal(-1_000_000L, ChangeBatchFormat.ReadInt64Compatible(ref reader, ColumnDataType.Int32, false));
        Assert.Equal(3_000_000_000UL, ChangeBatchFormat.ReadUInt64Compatible(ref reader, ColumnDataType.UInt32, false));
        Assert.Equal(12.5D, ChangeBatchFormat.ReadDoubleCompatible(ref reader, ColumnDataType.Single, false));
        Assert.Null(ChangeBatchFormat.ReadNullableInt64Compatible(ref reader, ColumnDataType.Int16, true));
        Assert.Equal(321L, ChangeBatchFormat.ReadNullableInt64Compatible(ref reader, ColumnDataType.Int16, true));
        Assert.Equal(0, reader.BytesRemaining);
    }

    [Fact]
    public void ReadCompatible_WhenSourceTypeCannotWidenToTarget_ThrowsDatabaseSchemaMismatchException()
    {
        byte[] buffer = new byte[16];
        using DataWriter writer = new(buffer);
        writer.Write(123L);
        int writtenCount = writer.WrittenCount;

        _ = Assert.Throws<DatabaseSchemaMismatchException>(() =>
        {
            DataReader reader = new(buffer.AsSpan(0, writtenCount));
            _ = ChangeBatchFormat.ReadInt32Compatible(ref reader, ColumnDataType.Int64, sourceIsNullable: false);
        });
    }

    [Fact]
    public void SkipColumnValue_AcrossAllColumnDataTypesAndNullables_AdvancesReaderCleanly()
    {
        byte[] buffer = new byte[512];
        using DataWriter writer = new(buffer);
        writer.Write(true);
        writer.Write((byte)1);
        writer.Write((sbyte)-2);
        writer.Write((short)-3);
        writer.Write((ushort)4);
        writer.Write(-5);
        writer.Write(6U);
        writer.Write(-7L);
        writer.Write(8UL);
        writer.Write(1.5F);
        writer.Write(2.5D);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Expand(16);
        writer.Advance(16);
        writer.Write(3);
        writer.Write("abc"u8);
        writer.Write(2);
        writer.Write([0xAA, 0xBB]);
        writer.Expand(32);
        writer.Advance(32);
        writer.Expand(32);
        writer.Advance(32);
        writer.Write((byte)0);
        writer.Write((byte)1);
        writer.Expand(32);
        writer.Advance(32);

        DataReader reader = new(buffer.AsSpan(0, writer.WrittenCount));
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Boolean, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Byte, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.SByte, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Int16, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.UInt16, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Int32, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.UInt32, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Int64, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.UInt64, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Single, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Double, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Decimal, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Guid, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.String, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Binary, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.BlobId, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Bytes32, false);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Int64, true);
        ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Bytes32, true);

        Assert.False(reader.IsFailed);
        Assert.Equal(0, reader.BytesRemaining);
    }

    [Fact]
    public void ReadDecimal_WithCorruptScaleOrFlags_ThrowsDatabaseCorruptionException()
    {
        byte[] scaleBuffer = new byte[16];
        using (DataWriter writer = new(scaleBuffer))
        {
            writer.Write(0);
            writer.Write(0);
            writer.Write(0);
            writer.Write(29 << 16);
        }

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(scaleBuffer);
            _ = ChangeBatchFormat.ReadValidatedDecimal(ref reader);
        });

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(scaleBuffer);
            _ = ChangeBatchFormat.ReadDecimalCompatible(ref reader, ColumnDataType.Decimal, sourceIsNullable: false);
        });

        byte[] reservedBitsBuffer = new byte[16];
        using (DataWriter writer = new(reservedBitsBuffer))
        {
            writer.Write(0);
            writer.Write(0);
            writer.Write(0);
            writer.Write(1);
        }

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(reservedBitsBuffer);
            _ = ChangeBatchFormat.ReadValidatedDecimal(ref reader);
        });

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(reservedBitsBuffer);
            _ = ChangeBatchFormat.ReadDecimalCompatible(ref reader, ColumnDataType.Decimal, sourceIsNullable: false);
        });
    }

    [Fact]
    public void ReadVariableLength_WithNegativeLengthLessThanMinusOne_ThrowsDatabaseCorruptionException()
    {
        byte[] buffer = new byte[4];
        using (DataWriter writer = new(buffer))
        {
            writer.Write(-2);
        }

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(buffer);
            ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.String, isNullable: false);
        });

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(buffer);
            ChangeBatchFormat.SkipColumnValue(ref reader, ColumnDataType.Binary, isNullable: false);
        });

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(buffer);
            _ = ChangeBatchFormat.ReadStringCompatible(ref reader, ColumnDataType.String);
        });

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            DataReader reader = new(buffer);
            _ = ChangeBatchFormat.ReadByteArrayCompatible(ref reader, ColumnDataType.Binary);
        });
    }
}
