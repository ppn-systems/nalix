// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.ComponentModel;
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
public static partial class ChangeBatchFormat
{
    /// <summary>
    /// Fixed byte header size of each encoded <see cref="ChangeEntry"/> (<c>TableId</c> 4B + <c>Action</c> 1B + <c>RowLength</c> 4B).
    /// </summary>
    public const int EntryHeaderSize = 9;

    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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

                if (len < -1)
                {
                    throw new DatabaseCorruptionException("Invalid negative variable-length column length.");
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

    /// <summary>
    /// Reads and validates a 16-byte <see cref="decimal"/> from <paramref name="reader"/>.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <returns>The decoded <see cref="decimal"/> value.</returns>
    public static decimal ReadValidatedDecimal(ref DataReader reader)
    {
        EnsureRemaining(ref reader, 16);

        int lo = reader.ReadInt32();
        int mid = reader.ReadInt32();
        int hi = reader.ReadInt32();
        int flags = reader.ReadInt32();

        if (reader.IsFailed)
        {
            throw new DatabaseCorruptionException("Truncated decimal payload.");
        }

        if ((flags & ~(int.MinValue | 0x00FF0000)) != 0 || (((uint)flags >> 16) & 0xFFU) > 28U)
        {
            throw new DatabaseCorruptionException("Invalid decimal flags.");
        }

        return new decimal([lo, mid, hi, flags]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureRemaining(ref DataReader reader, int needed)
    {
        if (reader.BytesRemaining < needed)
        {
            throw new DatabaseCorruptionException("Truncated column payload.");
        }
    }

    /// <summary>
    /// Reads an exact <paramref name="length"/>-byte array from <paramref name="reader"/> without applying network array-length caps.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <param name="length">The exact non-negative byte length to read.</param>
    /// <returns>The decoded byte array.</returns>
    /// <remarks>Infrastructure API invoked by source-generated row codecs; not intended for direct use.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static byte[] ReadRawBytes(ref DataReader reader, int length)
    {
        if (length < 0 || length > reader.BytesRemaining)
        {
            throw new DatabaseCorruptionException("Truncated binary payload.");
        }

        if (length == 0)
        {
            return [];
        }

        byte[] result = new byte[length];
        MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(length), length).CopyTo(result);
        reader.Advance(length);
        return result;
    }

    /// <summary>
    /// Returns the strict UTF-8 byte count of a string column value.
    /// </summary>
    /// <param name="value">The string value.</param>
    /// <returns>The number of UTF-8 bytes.</returns>
    /// <exception cref="EncoderFallbackException"><paramref name="value"/> is not valid UTF-16 (for example it holds an unpaired surrogate).</exception>
    /// <remarks>Infrastructure API invoked by source-generated row codecs; not intended for direct use.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static int GetUtf8ByteCount(string value) => s_strictUtf8.GetByteCount(value);

    /// <summary>
    /// Encodes a string column value as strict UTF-8 into <paramref name="destination"/>.
    /// </summary>
    /// <param name="value">The characters to encode.</param>
    /// <param name="destination">The destination buffer.</param>
    /// <returns>The number of bytes written.</returns>
    /// <exception cref="EncoderFallbackException"><paramref name="value"/> is not valid UTF-16 (for example it holds an unpaired surrogate).</exception>
    /// <remarks>Infrastructure API invoked by source-generated row codecs; not intended for direct use.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static int EncodeUtf8(ReadOnlySpan<char> value, Span<byte> destination) => s_strictUtf8.GetBytes(value, destination);

    /// <summary>
    /// Decodes a persisted string column payload as strict UTF-8.
    /// </summary>
    /// <param name="bytes">The UTF-8 payload.</param>
    /// <returns>The decoded string.</returns>
    /// <exception cref="DatabaseCorruptionException">The payload is not valid UTF-8.</exception>
    /// <remarks>Infrastructure API invoked by source-generated row codecs; not intended for direct use.</remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string DecodeUtf8String(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return s_strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new DatabaseCorruptionException("Invalid UTF-8 string payload.", ex);
        }
    }
}
