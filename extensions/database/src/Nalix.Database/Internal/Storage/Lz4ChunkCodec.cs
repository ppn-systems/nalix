// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Shared internal LZ4 + <see cref="XxHash32"/> chunk framing helpers reused by snapshots, tiered pages, and external blob files.
/// </summary>
internal static class Lz4ChunkCodec
{
    public const int ChunkSize = 65536;
    public const int ChunkHeaderSize = 12;
    public const int MinCompressBytes = 128;

    public static ReadOnlySpan<byte> CompressOrRaw(
        ReadOnlySpan<byte> raw,
        Span<byte> compressScratch,
        bool allowCompression,
        out bool isCompressed)
    {
        if (allowCompression && raw.Length >= MinCompressBytes)
        {
            int encoded = LZ4Codec.Encode(raw, compressScratch);
            if (encoded > 0 && encoded < raw.Length)
            {
                isCompressed = true;
                return compressScratch[..encoded];
            }
        }

        isCompressed = false;
        return raw;
    }

    public static void DecompressAndVerify(
        IStorageFile file,
        string fileName,
        long offset,
        int storedLen,
        int rawLen,
        uint expectedHash,
        Span<byte> rawDest,
        Span<byte> compressScratch)
    {
        if (storedLen == rawLen)
        {
            if (file.ReadAt(offset, rawDest[..rawLen]) != rawLen)
            {
                throw new DatabaseCorruptionException($"File '{fileName}' has a truncated chunk payload.");
            }
        }
        else
        {
            if (storedLen > compressScratch.Length ||
                file.ReadAt(offset, compressScratch[..storedLen]) != storedLen)
            {
                throw new DatabaseCorruptionException($"File '{fileName}' has a truncated compressed chunk payload.");
            }

            if (!LZ4Codec.TryDecode(compressScratch[..storedLen], rawDest[..rawLen], out int decoded) ||
                decoded != rawLen)
            {
                throw new DatabaseCorruptionException($"File '{fileName}' failed LZ4 decompression.");
            }
        }

        if (XxHash32.Compute(rawDest[..rawLen]) != expectedHash)
        {
            throw new DatabaseCorruptionException($"File '{fileName}' failed XxHash32 integrity check.");
        }
    }

    public static long WriteChunkFrame(
        IStorageFile file,
        long fileOffset,
        ReadOnlySpan<byte> raw,
        Span<byte> compressScratch,
        bool allowCompression,
        ref uint chainHash,
        out uint chunkHash)
    {
        chunkHash = XxHash32.Compute(raw);
        chainHash = XxHash32.Compute(raw, chainHash);

        ReadOnlySpan<byte> storedSpan = CompressOrRaw(raw, compressScratch, allowCompression, out bool _);

        Span<byte> chunkHdr = stackalloc byte[ChunkHeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(chunkHdr[..4], storedSpan.Length);
        BinaryPrimitives.WriteInt32LittleEndian(chunkHdr.Slice(4, 4), raw.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(chunkHdr.Slice(8, 4), chunkHash);

        file.WriteAt(fileOffset, chunkHdr);
        fileOffset += ChunkHeaderSize;
        file.WriteAt(fileOffset, storedSpan);
        return fileOffset + storedSpan.Length;
    }

    public static bool TryReadChunkHeader(
        IStorageFile file,
        string fileName,
        ref long fileOffset,
        out int storedLen,
        out int rawLen,
        out uint expectedHash)
    {
        Span<byte> chunkHdr = stackalloc byte[ChunkHeaderSize];
        if (file.ReadAt(fileOffset, chunkHdr) != ChunkHeaderSize)
        {
            throw new DatabaseCorruptionException($"File '{fileName}' has a truncated chunk header.");
        }

        fileOffset += ChunkHeaderSize;
        storedLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHdr[..4]);
        rawLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHdr.Slice(4, 4));
        expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.Slice(8, 4));
        return storedLen != 0 || rawLen != 0;
    }
}
