// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.InteropServices;
using System.Text;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Extensions;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Serialization;

public static partial class ChangeBatchFormat
{
    /// <summary>Reads a <see cref="bool"/> column from <paramref name="sourceType"/>.</summary>
    public static bool ReadBooleanCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        return sourceType == ColumnDataType.Boolean
            ? reader.ReadBoolean()
            : throw Incompatible(sourceType, ColumnDataType.Boolean);
    }

    /// <summary>Reads a nullable <see cref="bool"/> column from <paramref name="sourceType"/>.</summary>
    public static bool? ReadNullableBooleanCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadBooleanCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="byte"/> column from <paramref name="sourceType"/>.</summary>
    public static byte ReadByteCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        return sourceType == ColumnDataType.Byte
            ? reader.ReadByte()
            : throw Incompatible(sourceType, ColumnDataType.Byte);
    }

    /// <summary>Reads a nullable <see cref="byte"/> column from <paramref name="sourceType"/>.</summary>
    public static byte? ReadNullableByteCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadByteCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads an <see cref="sbyte"/> column from <paramref name="sourceType"/>.</summary>
    public static sbyte ReadSByteCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        return sourceType == ColumnDataType.SByte
            ? reader.ReadSByte()
            : throw Incompatible(sourceType, ColumnDataType.SByte);
    }

    /// <summary>Reads a nullable <see cref="sbyte"/> column from <paramref name="sourceType"/>.</summary>
    public static sbyte? ReadNullableSByteCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadSByteCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="short"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static short ReadInt16Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType == ColumnDataType.Int16)
        {
            return reader.ReadInt16();
        }

        if (sourceType == ColumnDataType.SByte)
        {
            return reader.ReadSByte();
        }

        if (sourceType == ColumnDataType.Byte)
        {
            return reader.ReadByte();
        }

        throw Incompatible(sourceType, ColumnDataType.Int16);
    }

    /// <summary>Reads a nullable <see cref="short"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static short? ReadNullableInt16Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadInt16Compatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="ushort"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static ushort ReadUInt16Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType == ColumnDataType.UInt16)
        {
            return reader.ReadUInt16();
        }

        if (sourceType == ColumnDataType.Byte)
        {
            return reader.ReadByte();
        }

        throw Incompatible(sourceType, ColumnDataType.UInt16);
    }

    /// <summary>Reads a nullable <see cref="ushort"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static ushort? ReadNullableUInt16Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadUInt16Compatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads an <see cref="int"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static int ReadInt32Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType == ColumnDataType.Int32)
        {
            return reader.ReadInt32();
        }

        if (sourceType == ColumnDataType.Int16)
        {
            return reader.ReadInt16();
        }

        if (sourceType == ColumnDataType.UInt16)
        {
            return reader.ReadUInt16();
        }

        if (sourceType == ColumnDataType.SByte)
        {
            return reader.ReadSByte();
        }

        if (sourceType == ColumnDataType.Byte)
        {
            return reader.ReadByte();
        }

        throw Incompatible(sourceType, ColumnDataType.Int32);
    }

    /// <summary>Reads a nullable <see cref="int"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static int? ReadNullableInt32Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadInt32Compatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="uint"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static uint ReadUInt32Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType == ColumnDataType.UInt32)
        {
            return reader.ReadUInt32();
        }

        if (sourceType == ColumnDataType.UInt16)
        {
            return reader.ReadUInt16();
        }

        if (sourceType == ColumnDataType.Byte)
        {
            return reader.ReadByte();
        }

        throw Incompatible(sourceType, ColumnDataType.UInt32);
    }

    /// <summary>Reads a nullable <see cref="uint"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static uint? ReadNullableUInt32Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadUInt32Compatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="long"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static long ReadInt64Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType == ColumnDataType.Int64)
        {
            return reader.ReadInt64();
        }

        if (sourceType == ColumnDataType.Int32)
        {
            return reader.ReadInt32();
        }

        if (sourceType == ColumnDataType.UInt32)
        {
            return reader.ReadUInt32();
        }

        if (sourceType == ColumnDataType.Int16)
        {
            return reader.ReadInt16();
        }

        if (sourceType == ColumnDataType.UInt16)
        {
            return reader.ReadUInt16();
        }

        if (sourceType == ColumnDataType.SByte)
        {
            return reader.ReadSByte();
        }

        if (sourceType == ColumnDataType.Byte)
        {
            return reader.ReadByte();
        }

        throw Incompatible(sourceType, ColumnDataType.Int64);
    }

    /// <summary>Reads a nullable <see cref="long"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static long? ReadNullableInt64Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadInt64Compatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="ulong"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static ulong ReadUInt64Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType == ColumnDataType.UInt64)
        {
            return reader.ReadUInt64();
        }

        if (sourceType == ColumnDataType.UInt32)
        {
            return reader.ReadUInt32();
        }

        if (sourceType == ColumnDataType.UInt16)
        {
            return reader.ReadUInt16();
        }

        if (sourceType == ColumnDataType.Byte)
        {
            return reader.ReadByte();
        }

        throw Incompatible(sourceType, ColumnDataType.UInt64);
    }

    /// <summary>Reads a nullable <see cref="ulong"/> column from <paramref name="sourceType"/> (supports widening).</summary>
    public static ulong? ReadNullableUInt64Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadUInt64Compatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="float"/> column from <paramref name="sourceType"/>.</summary>
    public static float ReadSingleCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        return sourceType == ColumnDataType.Single
            ? reader.ReadSingle()
            : throw Incompatible(sourceType, ColumnDataType.Single);
    }

    /// <summary>Reads a nullable <see cref="float"/> column from <paramref name="sourceType"/>.</summary>
    public static float? ReadNullableSingleCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadSingleCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="double"/> column from <paramref name="sourceType"/> (supports widening from <see cref="float"/>).</summary>
    public static double ReadDoubleCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType == ColumnDataType.Double)
        {
            return reader.ReadDouble();
        }

        if (sourceType == ColumnDataType.Single)
        {
            return reader.ReadSingle();
        }

        throw Incompatible(sourceType, ColumnDataType.Double);
    }

    /// <summary>
    /// Reads a nullable <see cref="double"/> column from <paramref name="sourceType"/> (supports widening from <see cref="float"/>).
    /// </summary>
    public static double? ReadNullableDoubleCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadDoubleCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="decimal"/> column from <paramref name="sourceType"/>.</summary>
    public static decimal ReadDecimalCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType != ColumnDataType.Decimal)
        {
            throw Incompatible(sourceType, ColumnDataType.Decimal);
        }

        return ReadValidatedDecimal(ref reader);
    }

    /// <summary>Reads a nullable <see cref="decimal"/> column from <paramref name="sourceType"/>.</summary>
    public static decimal? ReadNullableDecimalCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadDecimalCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="Guid"/> column from <paramref name="sourceType"/>.</summary>
    public static Guid ReadGuidCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType != ColumnDataType.Guid)
        {
            throw Incompatible(sourceType, ColumnDataType.Guid);
        }

        EnsureRemaining(ref reader, 16);
        Guid value = new(MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(16), 16));
        reader.Advance(16);
        return value;
    }

    /// <summary>Reads a nullable <see cref="Guid"/> column from <paramref name="sourceType"/>.</summary>
    public static Guid? ReadNullableGuidCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadGuidCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="BlobId"/> column from <paramref name="sourceType"/>.</summary>
    public static BlobId ReadBlobIdCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType is not ColumnDataType.BlobId and not ColumnDataType.Bytes32)
        {
            throw Incompatible(sourceType, ColumnDataType.BlobId);
        }

        EnsureRemaining(ref reader, Bytes32.Size);
        BlobId value = new(new Bytes32(MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(Bytes32.Size), Bytes32.Size)));
        reader.Advance(Bytes32.Size);
        return value;
    }

    /// <summary>Reads a nullable <see cref="BlobId"/> column from <paramref name="sourceType"/>.</summary>
    public static BlobId? ReadNullableBlobIdCompatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadBlobIdCompatible(ref reader, sourceType, sourceIsNullable: false);

    /// <summary>Reads a <see cref="Bytes32"/> column from <paramref name="sourceType"/>.</summary>
    public static Bytes32 ReadBytes32Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
    {
        ConsumeNullableTagForNonNullable(ref reader, sourceIsNullable);
        if (sourceType is not ColumnDataType.Bytes32 and not ColumnDataType.BlobId)
        {
            throw Incompatible(sourceType, ColumnDataType.Bytes32);
        }

        EnsureRemaining(ref reader, Bytes32.Size);
        Bytes32 value = new(MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(Bytes32.Size), Bytes32.Size));
        reader.Advance(Bytes32.Size);
        return value;
    }

    /// <summary>Reads a nullable <see cref="Bytes32"/> column from <paramref name="sourceType"/>.</summary>
    public static Bytes32? ReadNullableBytes32Compatible(ref DataReader reader, ColumnDataType sourceType, bool sourceIsNullable)
        => TryConsumeNull(ref reader, sourceIsNullable) ? null : ReadBytes32Compatible(ref reader, sourceType, sourceIsNullable: false);

    private static bool TryConsumeNull(ref DataReader reader, bool sourceIsNullable)
    {
        if (!sourceIsNullable)
        {
            return false;
        }

        EnsureRemaining(ref reader, 1);
        return reader.ReadByte() == 0;
    }

    private static void ConsumeNullableTagForNonNullable(ref DataReader reader, bool sourceIsNullable)
    {
        if (!sourceIsNullable)
        {
            return;
        }

        EnsureRemaining(ref reader, 1);
        if (reader.ReadByte() == 0)
        {
            throw new DatabaseSchemaMismatchException("Cannot migrate null persisted column value into a non-nullable column.");
        }
    }

    /// <summary>Reads a <see cref="string"/> column from <paramref name="sourceType"/>.</summary>
    public static string ReadStringCompatible(ref DataReader reader, ColumnDataType sourceType)
    {
        if (sourceType != ColumnDataType.String)
        {
            throw Incompatible(sourceType, ColumnDataType.String);
        }

        int len = reader.ReadInt32();
        if (reader.IsFailed)
        {
            throw new DatabaseCorruptionException("Truncated string length.");
        }

        if (len < -1)
        {
            throw new DatabaseCorruptionException("Invalid negative string length.");
        }

        if (len == -1)
        {
            return null!;
        }

        if (len == 0)
        {
            return string.Empty;
        }

        EnsureRemaining(ref reader, len);
        string value = Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(len), len));
        reader.Advance(len);
        return value;
    }

    /// <summary>Reads a <c>byte[]</c> column from <paramref name="sourceType"/>.</summary>
    public static byte[] ReadByteArrayCompatible(ref DataReader reader, ColumnDataType sourceType)
    {
        if (sourceType != ColumnDataType.Binary)
        {
            throw Incompatible(sourceType, ColumnDataType.Binary);
        }

        int len = reader.ReadInt32();
        if (reader.IsFailed)
        {
            throw new DatabaseCorruptionException("Truncated binary length.");
        }

        if (len < -1)
        {
            throw new DatabaseCorruptionException("Invalid negative binary length.");
        }

        if (len == -1)
        {
            return null!;
        }

        byte[] result = reader.ReadBytes(len);
        if (reader.IsFailed)
        {
            throw new DatabaseCorruptionException("Truncated binary payload.");
        }

        return result;
    }

    /// <summary>Reads a <see cref="ReadOnlyMemory{T}"/> column from <paramref name="sourceType"/>.</summary>
    public static ReadOnlyMemory<byte> ReadMemoryCompatible(ref DataReader reader, ColumnDataType sourceType)
    {
        if (sourceType != ColumnDataType.Binary)
        {
            throw Incompatible(sourceType, ColumnDataType.Binary);
        }

        int len = reader.ReadInt32();
        if (reader.IsFailed)
        {
            throw new DatabaseCorruptionException("Truncated binary length.");
        }

        if (len < -1)
        {
            throw new DatabaseCorruptionException("Invalid negative ReadOnlyMemory length.");
        }

        if (len == -1)
        {
            throw new DatabaseSchemaMismatchException("Cannot migrate null binary column value into a non-nullable ReadOnlyMemory<byte> column.");
        }

        if (len == 0)
        {
            return ReadOnlyMemory<byte>.Empty;
        }

        byte[] result = reader.ReadBytes(len);
        if (reader.IsFailed)
        {
            throw new DatabaseCorruptionException("Truncated binary payload.");
        }

        return new ReadOnlyMemory<byte>(result);
    }

    private static DatabaseSchemaMismatchException Incompatible(ColumnDataType source, ColumnDataType target)
        => new($"Cannot migrate persisted column type '{source}' to '{target}'.");
}
