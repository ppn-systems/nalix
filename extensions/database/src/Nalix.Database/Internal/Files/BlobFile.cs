// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Files;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Files;

/// <summary>
/// Reads a <c>blob_*.bin</c> file, whose payload is stored raw or in LZ4 chunks.
/// </summary>
internal sealed class BlobFile : IDisposable
{
    private const string NamePrefix = "blob_";
    private const string NameSuffix = ".bin";
    private const int IdLength = 64;
    private const uint HashSeed = 2166136261U;

    private readonly IStorageFile _file;
    private readonly string _fileName;
    private readonly bool _isCompressed;
    private readonly uint _expectedHash;
    private readonly int _chunkCount;

    private BlobFile(IStorageFile file, string fileName)
    {
        _file = file;
        _fileName = fileName;

        Span<byte> header = stackalloc byte[DatabaseFileSpool.HeaderSize];
        if (file.Length < DatabaseFileSpool.HeaderSize)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' has a truncated header.");
        }

        if (file.ReadAt(0L, header) != DatabaseFileSpool.HeaderSize ||
            !header[..6].SequenceEqual(DatabaseFileSpool.FileMagic) ||
            header[6] != DatabaseFileSpool.FormatVersion)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' has an invalid header.");
        }

        _isCompressed = (header[7] & DatabaseFileSpool.FlagCompressedChunked) != 0;
        this.Length = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(8, 8));
        _expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(16, 4));
        _chunkCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(20, 4));

        if (this.Length < 0L || this.Length > long.MaxValue - DatabaseFileSpool.HeaderSize || _chunkCount < 0)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' contains invalid metadata.");
        }

        if (!_isCompressed && DatabaseFileSpool.HeaderSize + this.Length > file.Length)
        {
            throw new DatabaseCorruptionException($"Blob '{fileName}' has truncated raw payload.");
        }
    }

    /// <summary>Gets the length of the uncompressed payload.</summary>
    public long Length { get; }

    public static string GetName(BlobId id) => $"{NamePrefix}{id.ToHexString()}{NameSuffix}";

    public static bool TryParseName(string fileName, out BlobId id)
    {
        id = default;
        return fileName.Length == NamePrefix.Length + IdLength + NameSuffix.Length &&
            fileName.StartsWith(NamePrefix, StringComparison.Ordinal) &&
            fileName.EndsWith(NameSuffix, StringComparison.Ordinal) &&
            BlobId.TryParse(fileName.AsSpan(NamePrefix.Length, IdLength), out id);
    }

    /// <exception cref="FileNotFoundException">There is no such blob.</exception>
    public static BlobFile Open(IStorageDevice device, BlobId id)
    {
        if (id.IsEmpty)
        {
            throw new FileNotFoundException("Blob identifier cannot be empty.");
        }

        string fileName = GetName(id);
        if (!device.FileExists(fileName))
        {
            throw new FileNotFoundException($"Stored blob '{id}' was not found.", fileName);
        }

        IStorageFile file = device.OpenFile(fileName, writable: false);
        try
        {
            return new BlobFile(file, fileName);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads the whole payload, whose length <paramref name="destination"/> has, and verifies its hash.
    /// </summary>
    public void ReadAll(Span<byte> destination)
    {
        if (destination.IsEmpty)
        {
            return;
        }

        uint hash;
        if (_isCompressed)
        {
            hash = this.ReadChunks(0L, destination, computeHash: true);
        }
        else
        {
            this.ReadRaw(0L, destination);
            hash = XxHash32.Compute(destination, HashSeed);
        }

        if (hash != _expectedHash)
        {
            throw new DatabaseCorruptionException($"Blob '{_fileName}' failed overall XxHash32 verification.");
        }
    }

    /// <summary>
    /// Reads from <paramref name="offset"/> until <paramref name="destination"/> is full or the payload ends.
    /// </summary>
    /// <returns>The number of bytes read.</returns>
    public int ReadRange(long offset, Span<byte> destination)
    {
        if (offset >= this.Length)
        {
            return 0;
        }

        destination = destination[..(int)Math.Min(destination.Length, this.Length - offset)];
        if (_isCompressed)
        {
            _ = this.ReadChunks(offset, destination, computeHash: false);
        }
        else
        {
            this.ReadRaw(offset, destination);
        }

        return destination.Length;
    }

    public void Dispose() => _file.Dispose();

    private void ReadRaw(long offset, Span<byte> destination)
    {
        if (_file.ReadAt(DatabaseFileSpool.HeaderSize + offset, destination) != destination.Length)
        {
            throw new DatabaseCorruptionException($"Blob '{_fileName}' has truncated raw payload.");
        }
    }

    /// <summary>
    /// Fills <paramref name="destination"/> from the chunks that overlap it. Each of them is verified by its own hash.
    /// </summary>
    /// <returns>The hash over all chunks, which only makes sense with <paramref name="computeHash"/> and the whole payload.</returns>
    private uint ReadChunks(long offset, Span<byte> destination, bool computeHash)
    {
        uint hash = HashSeed;
        long end = offset + destination.Length;
        long position = 0L;
        long cursor = DatabaseFileSpool.HeaderSize;
        int copied = 0;
        byte[]? partialChunk = null;
        byte[] scratch = BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(DatabaseFileSpool.ChunkSize));
        try
        {
            for (int i = 0; i < _chunkCount && position < end; i++)
            {
                _ = Lz4ChunkCodec.TryReadChunkHeader(
                    _file,
                    _fileName,
                    ref cursor,
                    out int storedLength,
                    out int rawLength,
                    out uint chunkHash);
                if (storedLength <= 0 ||
                    storedLength > scratch.Length ||
                    rawLength is <= 0 or > DatabaseFileSpool.ChunkSize ||
                    rawLength > this.Length - position)
                {
                    throw new DatabaseCorruptionException($"Blob '{_fileName}' has invalid chunk dimensions.");
                }

                long chunkEnd = position + rawLength;
                if (position >= offset && chunkEnd <= end)
                {
                    Span<byte> chunk = destination.Slice(copied, rawLength);
                    Lz4ChunkCodec.DecompressAndVerify(_file, _fileName, cursor, storedLength, rawLength, chunkHash, chunk, scratch);
                    if (computeHash)
                    {
                        hash = XxHash32.Compute(chunk, hash);
                    }

                    copied += rawLength;
                }
                else if (chunkEnd > offset)
                {
                    partialChunk ??= BufferLease.ByteArrayPool.Rent(DatabaseFileSpool.ChunkSize);
                    Lz4ChunkCodec.DecompressAndVerify(_file, _fileName, cursor, storedLength, rawLength, chunkHash, partialChunk, scratch);
                    int start = (int)Math.Max(0L, offset - position);
                    int length = (int)Math.Min(rawLength, end - position) - start;
                    partialChunk.AsSpan(start, length).CopyTo(destination[copied..]);
                    copied += length;
                }

                cursor += storedLength;
                position = chunkEnd;
            }
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(scratch);
            if (partialChunk is not null)
            {
                BufferLease.ByteArrayPool.Return(partialChunk);
            }
        }

        if (copied != destination.Length)
        {
            throw new DatabaseCorruptionException($"Blob '{_fileName}' has truncated compressed payload.");
        }

        return hash;
    }
}
