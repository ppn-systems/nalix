// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Extensions;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Serialization;

/// <summary>
/// Canonical binary framing helpers used by <c>Nalix.Database</c> for Write-Ahead Log (WAL) entries, snapshots, and post-commit change observers.
/// </summary>
public static class ChangeBatchFormat
{
    /// <summary>
    /// Fixed byte header size of each encoded <see cref="ChangeEntry"/> (<c>TableId</c> 4B + <c>Action</c> 1B + <c>RowLength</c> 4B).
    /// </summary>
    public const int EntryHeaderSize = 9;

    /// <summary>
    /// Writes a single change entry header to <paramref name="writer"/>; the caller immediately writes <paramref name="rowByteLength"/> bytes next.
    /// </summary>
    /// <param name="writer">The destination binary writer.</param>
    /// <param name="tableId">The table identifier.</param>
    /// <param name="action">The mutation action.</param>
    /// <param name="rowByteLength">The exact byte length of the serialized row that follows.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteEntryHeader(
        ref DataWriter writer,
        TableId tableId,
        ChangeAction action,
        int rowByteLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rowByteLength);

        writer.Write(tableId.Value);
        writer.Write((byte)action);
        writer.Write(rowByteLength);
    }

    /// <summary>
    /// Writes a 9-byte change entry header directly into <paramref name="destination"/> (used for single-pass header patching).
    /// </summary>
    /// <param name="destination">The destination span (at least 9 bytes).</param>
    /// <param name="tableId">The table identifier.</param>
    /// <param name="action">The mutation action.</param>
    /// <param name="rowByteLength">The exact byte length of the serialized row that follows.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteEntryHeaderAt(
        Span<byte> destination,
        TableId tableId,
        ChangeAction action,
        int rowByteLength)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination[..4], tableId.Value);
        destination[4] = (byte)action;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(5, 4), rowByteLength);
    }

    /// <summary>
    /// Reads a single change entry as a zero-copy span view from <paramref name="reader"/>.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <param name="backingSpan">The backing span wrapped by <paramref name="reader"/>.</param>
    /// <param name="tableId">Receives the table identifier.</param>
    /// <param name="action">Receives the mutation action.</param>
    /// <param name="rowBytes">Receives the row payload slice.</param>
    /// <returns><see langword="true"/> if an entry was read; <see langword="false"/> if at end of stream.</returns>
    public static bool TryReadEntrySpan(
        ref DataReader reader,
        ReadOnlySpan<byte> backingSpan,
        out TableId tableId,
        out ChangeAction action,
        out ReadOnlySpan<byte> rowBytes)
    {
        if (!TryReadEntryHeader(ref reader, out tableId, out action, out int startOffset, out int rowLength))
        {
            rowBytes = ReadOnlySpan<byte>.Empty;
            return false;
        }

        rowBytes = backingSpan.Slice(startOffset, rowLength);
        return true;
    }

    /// <summary>
    /// Reads a single change entry as a sliced <see cref="ReadOnlyMemory{T}"/> from <paramref name="reader"/>.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <param name="backingMemory">The backing memory wrapped by <paramref name="reader"/>.</param>
    /// <param name="entry">Receives the decoded <see cref="ChangeEntry"/>.</param>
    /// <returns><see langword="true"/> if an entry was read; <see langword="false"/> if at end of stream.</returns>
    public static bool TryReadEntry(
        ref DataReader reader,
        ReadOnlyMemory<byte> backingMemory,
        out ChangeEntry entry)
    {
        if (!TryReadEntryHeader(ref reader, out TableId tableId, out ChangeAction action, out int startOffset, out int rowLength))
        {
            entry = default;
            return false;
        }

        entry = new ChangeEntry(tableId, action, backingMemory.Slice(startOffset, rowLength));
        return true;
    }

    /// <summary>
    /// Writes a snapshot row length prefix to <paramref name="writer"/> before the serialized row bytes.
    /// </summary>
    /// <param name="writer">The destination binary writer.</param>
    /// <param name="rowByteLength">The exact byte length of the serialized row that follows.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteSnapshotRowHeader(ref DataWriter writer, int rowByteLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rowByteLength);
        writer.Write(rowByteLength);
    }

    /// <summary>
    /// Reads the next snapshot row payload slice from <paramref name="reader"/>.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <param name="backingSpan">The backing span wrapped by <paramref name="reader"/>.</param>
    /// <param name="rowBytes">Receives the row payload slice.</param>
    /// <returns><see langword="true"/> if a row was read; <see langword="false"/> if at end of stream.</returns>
    public static bool TryReadSnapshotRowSpan(
        ref DataReader reader,
        ReadOnlySpan<byte> backingSpan,
        out ReadOnlySpan<byte> rowBytes)
    {
        if (reader.BytesRemaining == 0)
        {
            rowBytes = ReadOnlySpan<byte>.Empty;
            return false;
        }

        if (reader.BytesRemaining < sizeof(int))
        {
            throw new DatabaseCorruptionException("Snapshot row header is truncated.");
        }

        int rowLength = reader.ReadInt32();
        if (reader.IsFailed || rowLength < 0 || rowLength > reader.BytesRemaining)
        {
            throw new DatabaseCorruptionException("Snapshot row payload is truncated or invalid.");
        }

        int start = reader.BytesRead;
        reader.Advance(rowLength);

        rowBytes = backingSpan.Slice(start, rowLength);
        return true;
    }

    private static bool TryReadEntryHeader(
        ref DataReader reader,
        out TableId tableId,
        out ChangeAction action,
        out int startOffset,
        out int rowLength)
    {
        if (reader.BytesRemaining == 0)
        {
            tableId = default;
            action = ChangeAction.None;
            startOffset = 0;
            rowLength = 0;
            return false;
        }

        if (reader.BytesRemaining < EntryHeaderSize)
        {
            throw new DatabaseCorruptionException("Change batch entry header is truncated.");
        }

        uint rawTableId = reader.ReadUInt32();
        ChangeAction rawAction = (ChangeAction)reader.ReadByte();
        rowLength = reader.ReadInt32();

        if (reader.IsFailed || rowLength < 0 || rowLength > reader.BytesRemaining)
        {
            throw new DatabaseCorruptionException("Change batch entry row payload is truncated or invalid.");
        }

        startOffset = reader.BytesRead;
        reader.Advance(rowLength);

        tableId = new TableId(rawTableId);
        action = rawAction;
        return true;
    }

    /// <summary>
    /// Advances <paramref name="reader"/> past a single column value encoded as <paramref name="dataType"/>,
    /// handling nullable value-type prefixes.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <param name="dataType">The persisted column data type.</param>
    /// <param name="isNullable">Whether the persisted column is a nullable value type.</param>
    public static void SkipColumnValue(ref DataReader reader, ColumnDataType dataType, bool isNullable)
    {
        if (isNullable && dataType is not ColumnDataType.String and not ColumnDataType.Binary)
        {
            EnsureRemaining(ref reader, 1);
            if (reader.ReadByte() == 0)
            {
                return;
            }
        }

        switch (dataType)
        {
            case ColumnDataType.Boolean:
            case ColumnDataType.Byte:
            case ColumnDataType.SByte:
                EnsureRemaining(ref reader, 1);
                reader.Advance(1);
                break;
            case ColumnDataType.Int16:
            case ColumnDataType.UInt16:
                EnsureRemaining(ref reader, 2);
                reader.Advance(2);
                break;
            case ColumnDataType.Int32:
            case ColumnDataType.UInt32:
            case ColumnDataType.Single:
                EnsureRemaining(ref reader, 4);
                reader.Advance(4);
                break;
            case ColumnDataType.Int64:
            case ColumnDataType.UInt64:
            case ColumnDataType.Double:
                EnsureRemaining(ref reader, 8);
                reader.Advance(8);
                break;
            case ColumnDataType.Decimal:
            case ColumnDataType.Guid:
                EnsureRemaining(ref reader, 16);
                reader.Advance(16);
                break;
            case ColumnDataType.BlobId:
            case ColumnDataType.Bytes32:
                EnsureRemaining(ref reader, Bytes32.Size);
                reader.Advance(Bytes32.Size);
                break;
            case ColumnDataType.String:
            case ColumnDataType.Binary:
                int len = reader.ReadInt32();
                if (reader.IsFailed)
                {
                    throw new DatabaseCorruptionException("Truncated variable-length column header.");
                }

                if (len > 0)
                {
                    EnsureRemaining(ref reader, len);
                    reader.Advance(len);
                }

                break;
            default:
                throw new DatabaseSchemaMismatchException($"Unsupported source column type '{dataType}'.");
        }
    }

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

        Span<int> bits = [reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()];
        return new decimal(bits);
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

        if (len < 0)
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

        if (len < 0)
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

        if (len < 0)
        {
            throw new DatabaseCorruptionException("Invalid negative ReadOnlyMemory length.");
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureRemaining(ref DataReader reader, int needed)
    {
        if (reader.BytesRemaining < needed)
        {
            throw new DatabaseCorruptionException("Truncated column payload.");
        }
    }

    private static DatabaseSchemaMismatchException Incompatible(ColumnDataType source, ColumnDataType target)
        => new($"Cannot migrate persisted column type '{source}' to '{target}'.");
}
