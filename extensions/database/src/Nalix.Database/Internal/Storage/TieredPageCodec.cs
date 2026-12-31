// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using Nalix.Codec.Extensions;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Serializes and restores evicted cold <see cref="DataPage{TRow}"/> arrays as checksummed,
/// optionally LZ4-compressed swap files (<c>tier_&lt;tableId&gt;_&lt;pageId&gt;.pag</c>) on <see cref="IStorageDevice"/>.
/// </summary>
internal static class TieredPageCodec
{
    private const int HeaderSize = 20;
    private const byte FormatVersion = 2;
    private const byte FlagCompressed = 1;

    private static ReadOnlySpan<byte> PageMagic => "NLXPAG"u8;

    public static string GetSwapFileName(TableId tableId, uint pageId)
        => string.Format(CultureInfo.InvariantCulture, "tier_{0:X8}_{1:D8}.pag", tableId.Value, pageId);

    public static string GetTempSwapFileName(TableId tableId, uint pageId)
        => string.Format(CultureInfo.InvariantCulture, "tier_{0:X8}_{1:D8}.tmp", tableId.Value, pageId);

    public static void WritePage<TRow>(
        IStorageDevice device,
        TableId tableId,
        uint pageId,
        int capacitySlots,
        TRow[] slots,
        ulong[] occupiedBits,
        int liveRowCount,
        bool compress)
        where TRow : struct, ITableRow<TRow>
    {
        ArgumentNullException.ThrowIfNull(device);

        int uncompressedBytes = 0;
        for (int w = 0; w < occupiedBits.Length; w++)
        {
            ulong word = occupiedBits[w];
            while (word != 0UL)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(word);
                word &= word - 1UL;
                int slotIndex = (w << 6) + bit;
                if (slotIndex < capacitySlots)
                {
                    uncompressedBytes += sizeof(ushort) + sizeof(int) + TRow.GetSerializedSize(in slots[slotIndex]);
                }
            }
        }

        byte[] rawBuf = uncompressedBytes > 0 ? BufferLease.ByteArrayPool.Rent(uncompressedBytes) : [];
        byte[] compBuf = [];
        try
        {
            if (uncompressedBytes > 0)
            {
                DataWriter writer = new(rawBuf.AsSpan(0, uncompressedBytes));
                try
                {
                    for (int w = 0; w < occupiedBits.Length; w++)
                    {
                        ulong word = occupiedBits[w];
                        while (word != 0UL)
                        {
                            int bit = System.Numerics.BitOperations.TrailingZeroCount(word);
                            word &= word - 1UL;
                            int slotIndex = (w << 6) + bit;
                            if (slotIndex < capacitySlots)
                            {
                                ref TRow rowRef = ref slots[slotIndex];
                                int rowLen = TRow.GetSerializedSize(in rowRef);
                                writer.Write((ushort)slotIndex);
                                writer.Write(rowLen);
                                TRow.Write(ref writer, in rowRef);
                            }
                        }
                    }
                }
                finally
                {
                    writer.Dispose();
                }
            }

            ReadOnlySpan<byte> rawSpan = rawBuf.AsSpan(0, uncompressedBytes);
            uint hash = XxHash32.Compute(rawSpan);

            byte flags = 0;
            if (compress)
            {
                flags = FlagCompressed;
                compBuf = BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(Lz4ChunkCodec.ChunkSize));
            }

            string tempName = GetTempSwapFileName(tableId, pageId);
            string finalName = GetSwapFileName(tableId, pageId);

            using (IStorageFile file = device.OpenFile(tempName, writable: true, truncate: true))
            {
                Span<byte> hdr = stackalloc byte[HeaderSize];
                PageMagic.CopyTo(hdr[..6]);
                hdr[6] = FormatVersion;
                hdr[7] = flags;
                BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(8, 4), liveRowCount);
                BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(12, 4), uncompressedBytes);
                BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), hash);

                file.WriteAt(0L, hdr);
                long fileOffset = HeaderSize;
                uint chainHash = XxHash32.Compute(hdr);

                int rawOffset = 0;
                while (rawOffset < uncompressedBytes)
                {
                    int chunkLen = Math.Min(Lz4ChunkCodec.ChunkSize, uncompressedBytes - rawOffset);
                    fileOffset = Lz4ChunkCodec.WriteChunkFrame(
                        file,
                        fileOffset,
                        rawSpan.Slice(rawOffset, chunkLen),
                        compBuf,
                        compress,
                        ref chainHash);
                    rawOffset += chunkLen;
                }

                Span<byte> eof = stackalloc byte[Lz4ChunkCodec.ChunkHeaderSize];
                BinaryPrimitives.WriteInt32LittleEndian(eof[..4], 0);
                BinaryPrimitives.WriteInt32LittleEndian(eof.Slice(4, 4), 0);
                BinaryPrimitives.WriteUInt32LittleEndian(eof.Slice(8, 4), chainHash);
                file.WriteAt(fileOffset, eof);

                file.Flush(flushToDisk: false);
            }

            device.MoveFile(tempName, finalName, overwrite: true);
        }
        finally
        {
            if (rawBuf.Length > 0)
            {
                BufferLease.ByteArrayPool.Return(rawBuf);
            }

            if (compBuf.Length > 0)
            {
                BufferLease.ByteArrayPool.Return(compBuf);
            }
        }
    }

    public static TRow[] ReadPage<TRow>(
        IStorageDevice device,
        TableId tableId,
        uint pageId,
        int capacitySlots)
        where TRow : struct, ITableRow<TRow>
    {
        ArgumentNullException.ThrowIfNull(device);

        string fileName = GetSwapFileName(tableId, pageId);
        using IStorageFile file = device.OpenFile(fileName, writable: false);

        if (file.Length < HeaderSize)
        {
            throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' has a truncated header.");
        }

        Span<byte> hdr = stackalloc byte[HeaderSize];
        if (file.ReadAt(0L, hdr) != HeaderSize ||
            !hdr[..6].SequenceEqual(PageMagic) ||
            hdr[6] != FormatVersion)
        {
            throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' has an invalid header.");
        }

        int liveRowCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(8, 4));
        int uncompressedBytes = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(12, 4));
        uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(16, 4));

        if (liveRowCount <= 0 || uncompressedBytes <= 0)
        {
            throw new DatabaseCorruptionException(
                $"Tiered swap file '{fileName}' contains invalid metadata (liveRowCount={liveRowCount}, uncompressedBytes={uncompressedBytes}).");
        }

        TRow[] slots = System.Buffers.ArrayPool<TRow>.Shared.Rent(capacitySlots);

        byte[] rawBuf = BufferLease.ByteArrayPool.Rent(uncompressedBytes);
        byte[] compBuf = BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(Lz4ChunkCodec.ChunkSize));
        try
        {
            long fileOffset = HeaderSize;
            uint chainHash = XxHash32.Compute(hdr);
            int rawOffset = 0;

            while (true)
            {
                bool hasChunk = Lz4ChunkCodec.TryReadChunkHeader(
                    file,
                    fileName,
                    ref fileOffset,
                    out int chunkStoredLen,
                    out int chunkRawLen,
                    out uint chunkHash);

                if (!hasChunk)
                {
                    // EOF sentinel carries the running chain hash in its hash slot.
                    if (chunkHash != chainHash || rawOffset != uncompressedBytes || fileOffset != file.Length)
                    {
                        throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' failed chunk chain verification.");
                    }

                    break;
                }

                if (chunkRawLen <= 0 ||
                    chunkRawLen > Lz4ChunkCodec.ChunkSize ||
                    rawOffset + chunkRawLen > uncompressedBytes ||
                    chunkStoredLen <= 0 ||
                    chunkStoredLen > compBuf.Length)
                {
                    throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' has invalid chunk lengths.");
                }

                Span<byte> rawSlice = rawBuf.AsSpan(rawOffset, chunkRawLen);
                Lz4ChunkCodec.DecompressAndVerify(
                    file,
                    fileName,
                    fileOffset,
                    chunkStoredLen,
                    chunkRawLen,
                    chunkHash,
                    rawSlice,
                    compBuf);

                chainHash = XxHash32.Compute(rawSlice, chainHash);
                fileOffset += chunkStoredLen;
                rawOffset += chunkRawLen;
            }

            if (XxHash32.Compute(rawBuf.AsSpan(0, uncompressedBytes)) != expectedHash)
            {
                throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' failed XxHash32 integrity check.");
            }

            ReadOnlySpan<byte> rawSpan = rawBuf.AsSpan(0, uncompressedBytes);

            DataReader reader = new(rawSpan);
            try
            {
                for (int i = 0; i < liveRowCount; i++)
                {
                    ushort slotIndex = reader.ReadUInt16();
                    int rowLen = reader.ReadInt32();
                    if (reader.IsFailed || slotIndex >= capacitySlots || rowLen < 0 || rowLen > reader.BytesRemaining)
                    {
                        throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' contains a corrupt row entry.");
                    }

                    int rowEnd = reader.BytesRead + rowLen;
                    slots[slotIndex] = TRow.Read(ref reader);
                    if (reader.IsFailed || reader.BytesRead != rowEnd)
                    {
                        throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' row byte length mismatch.");
                    }
                }

                if (reader.BytesRemaining != 0)
                {
                    throw new DatabaseCorruptionException($"Tiered swap file '{fileName}' contains unexpected trailing bytes.");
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
            System.Buffers.ArrayPool<TRow>.Shared.Return(slots, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<TRow>());
            throw;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rawBuf);
            BufferLease.ByteArrayPool.Return(compBuf);
        }
    }
}
