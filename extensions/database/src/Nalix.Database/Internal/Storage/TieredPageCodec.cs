// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nalix.Codec.Extensions;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Serializes and restores evicted cold <see cref="DataPage{TRow}"/> arrays as checksummed,
/// optionally LZ4-compressed records inside the shared <see cref="TieredSwapFile"/>.
/// </summary>
/// <remarks>
/// Record layout (little-endian): magic <c>NSWP</c>, table id, page id, live row count, raw length,
/// stored length, XxHash32 of the raw payload, then 64 KiB chunks framed as <c>[int stored][int raw][bytes]</c> (LZ4 when stored differs from raw).
/// Each raw entry is <c>[ushort slot][int rowLength][row bytes]</c>.
/// </remarks>
internal static class TieredPageCodec
{
    private const int HeaderSize = 28;
    private const int ChunkHeaderSize = 8;
    private const uint RecordMagic = 0x5057534EU; // "NSWP"

    public static void WritePage<TRow>(
        TieredSwapFile swap,
        TableId tableId,
        uint pageId,
        int capacitySlots,
        TRow[] slots,
        ulong[] occupiedBits,
        int liveRowCount,
        bool compress)
        where TRow : struct, ITableRow<TRow>
    {
        ArgumentNullException.ThrowIfNull(swap);

        int rawLength = 0;
        for (int w = 0; w < occupiedBits.Length; w++)
        {
            ulong word = occupiedBits[w];
            while (word != 0UL)
            {
                int slotIndex = (w << 6) + BitOperations.TrailingZeroCount(word);
                word &= word - 1UL;
                if (slotIndex < capacitySlots)
                {
                    rawLength += sizeof(ushort) + sizeof(int) + TRow.GetSerializedSize(in slots[slotIndex]);
                }
            }
        }

        byte[] rawBuf = BufferLease.ByteArrayPool.Rent(Math.Max(1, rawLength));
        int chunkCount = (rawLength + Lz4ChunkCodec.ChunkSize - 1) / Lz4ChunkCodec.ChunkSize;
        byte[] recordBuf = BufferLease.ByteArrayPool.Rent(
            HeaderSize + (chunkCount * (ChunkHeaderSize + LZ4BlockEncoder.GetMaxLength(Lz4ChunkCodec.ChunkSize))));
        try
        {
            DataWriter writer = new(rawBuf.AsSpan(0, rawLength));
            try
            {
                for (int w = 0; w < occupiedBits.Length; w++)
                {
                    ulong word = occupiedBits[w];
                    while (word != 0UL)
                    {
                        int slotIndex = (w << 6) + BitOperations.TrailingZeroCount(word);
                        word &= word - 1UL;
                        if (slotIndex < capacitySlots)
                        {
                            ref TRow rowRef = ref slots[slotIndex];
                            writer.Write((ushort)slotIndex);
                            writer.Write(TRow.GetSerializedSize(in rowRef));
                            TRow.Write(ref writer, in rowRef);
                        }
                    }
                }
            }
            finally
            {
                writer.Dispose();
            }

            ReadOnlySpan<byte> raw = rawBuf.AsSpan(0, rawLength);
            int position = HeaderSize;
            for (int rawOffset = 0; rawOffset < rawLength; rawOffset += Lz4ChunkCodec.ChunkSize)
            {
                ReadOnlySpan<byte> chunk = raw.Slice(rawOffset, Math.Min(Lz4ChunkCodec.ChunkSize, rawLength - rawOffset));
                Span<byte> destination = recordBuf.AsSpan(position + ChunkHeaderSize);
                int storedChunk = Lz4ChunkCodec.CompressOrRaw(chunk, destination, compress, out bool isCompressed).Length;
                if (!isCompressed)
                {
                    chunk.CopyTo(destination);
                }

                BinaryPrimitives.WriteInt32LittleEndian(recordBuf.AsSpan(position, 4), storedChunk);
                BinaryPrimitives.WriteInt32LittleEndian(recordBuf.AsSpan(position + 4, 4), chunk.Length);
                position += ChunkHeaderSize + storedChunk;
            }

            int storedLength = position - HeaderSize;
            Span<byte> header = recordBuf.AsSpan(0, HeaderSize);
            BinaryPrimitives.WriteUInt32LittleEndian(header[..4], RecordMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), tableId.Value);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(8, 4), pageId);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(12, 4), liveRowCount);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), rawLength);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(20, 4), storedLength);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(24, 4), XxHash32.Compute(raw));

            swap.Write(tableId, pageId, recordBuf.AsSpan(0, position));
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rawBuf);
            BufferLease.ByteArrayPool.Return(recordBuf);
        }
    }

    public static TRow[] ReadPage<TRow>(
        TieredSwapFile swap,
        TableId tableId,
        uint pageId,
        int capacitySlots)
        where TRow : struct, ITableRow<TRow>
    {
        ArgumentNullException.ThrowIfNull(swap);

        byte[] recordBuf = swap.RentRead(tableId, pageId, out int recordLength);
        byte[] rawBuf = [];
        TRow[] slots = ArrayPool<TRow>.Shared.Rent(capacitySlots);
        try
        {
            ReadOnlySpan<byte> record = recordBuf.AsSpan(0, recordLength);
            if (record.Length < HeaderSize ||
                BinaryPrimitives.ReadUInt32LittleEndian(record[..4]) != RecordMagic ||
                BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(4, 4)) != tableId.Value ||
                BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(8, 4)) != pageId)
            {
                throw Corrupt(tableId, pageId, "has an invalid header");
            }

            int liveRowCount = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(12, 4));
            int rawLength = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(16, 4));
            int storedLength = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(20, 4));
            uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(24, 4));
            if (liveRowCount <= 0 ||
                liveRowCount > capacitySlots ||
                storedLength <= 0 ||
                storedLength != record.Length - HeaderSize ||
                rawLength <= 0 ||
                rawLength > storedLength * 256L)
            {
                throw Corrupt(tableId, pageId, "contains invalid metadata");
            }

            rawBuf = BufferLease.ByteArrayPool.Rent(rawLength);
            Span<byte> rawSpan = rawBuf.AsSpan(0, rawLength);
            int position = HeaderSize;
            int rawOffset = 0;
            while (position < record.Length)
            {
                if (record.Length - position < ChunkHeaderSize)
                {
                    throw Corrupt(tableId, pageId, "has a truncated chunk header");
                }

                int storedChunk = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(position, 4));
                int rawChunk = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(position + 4, 4));
                position += ChunkHeaderSize;
                if (rawChunk <= 0 ||
                    rawChunk > Lz4ChunkCodec.ChunkSize ||
                    rawChunk > rawLength - rawOffset ||
                    storedChunk <= 0 ||
                    storedChunk > record.Length - position)
                {
                    throw Corrupt(tableId, pageId, "has invalid chunk lengths");
                }

                ReadOnlySpan<byte> stored = record.Slice(position, storedChunk);
                Span<byte> destination = rawSpan.Slice(rawOffset, rawChunk);
                if (storedChunk == rawChunk)
                {
                    stored.CopyTo(destination);
                }
                else if (!LZ4Codec.TryDecode(stored, destination, out int decoded) || decoded != rawChunk)
                {
                    throw Corrupt(tableId, pageId, "failed LZ4 decompression");
                }

                position += storedChunk;
                rawOffset += rawChunk;
            }

            if (rawOffset != rawLength)
            {
                throw Corrupt(tableId, pageId, "has a payload length mismatch");
            }

            ReadOnlySpan<byte> raw = rawSpan;
            if (XxHash32.Compute(raw) != expectedHash)
            {
                throw Corrupt(tableId, pageId, "failed XxHash32 integrity check");
            }

            DataReader reader = new(raw);
            try
            {
                for (int i = 0; i < liveRowCount; i++)
                {
                    ushort slotIndex = reader.ReadUInt16();
                    int rowLen = reader.ReadInt32();
                    if (reader.IsFailed || slotIndex >= capacitySlots || rowLen < 0 || rowLen > reader.BytesRemaining)
                    {
                        throw Corrupt(tableId, pageId, "contains a corrupt row entry");
                    }

                    int rowEnd = reader.BytesRead + rowLen;
                    slots[slotIndex] = TRow.Read(ref reader);
                    if (reader.IsFailed || reader.BytesRead != rowEnd)
                    {
                        throw Corrupt(tableId, pageId, "has a row byte length mismatch");
                    }
                }

                if (reader.BytesRemaining != 0)
                {
                    throw Corrupt(tableId, pageId, "contains unexpected trailing bytes");
                }
            }
            finally
            {
                reader.Dispose();
            }

            return slots;
        }
        catch
        {
            ArrayPool<TRow>.Shared.Return(slots, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
            throw;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(recordBuf);
            if (rawBuf.Length > 0)
            {
                BufferLease.ByteArrayPool.Return(rawBuf);
            }
        }
    }

    private static DatabaseCorruptionException Corrupt(TableId tableId, uint pageId, string reason)
        => new($"Tiered swap image for table {tableId.Value} page {pageId} {reason}.");
}
