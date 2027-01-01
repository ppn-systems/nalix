// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Files;

/// <summary>
/// Streaming upload writer that hashes content with SHA-256, optionally compresses in 64 KiB LZ4 chunks,
/// and atomically commits the deduplicated file into <see cref="DatabaseFileStore"/>.
/// </summary>
public sealed class DatabaseFileSpool : IDisposable
{
    internal const int HeaderSize = 24;
    internal const int ChunkSize = Lz4ChunkCodec.ChunkSize;
    internal const int ChunkHeaderSize = Lz4ChunkCodec.ChunkHeaderSize;
    internal const byte FormatVersion = 1;
    internal const byte FlagCompressedChunked = 1;

    internal static ReadOnlySpan<byte> FileMagic => "NLXBLB"u8;

    private readonly DatabaseFileStore _store;
    private readonly IStorageDevice _device;
    private readonly string _tempFileName;
    private readonly string _name;
    private readonly bool _compress;
    private readonly bool _flushToDisk;
    private readonly IncrementalHash _sha256;
    private IStorageFile? _file;
    private byte[] _chunkBuffer;
    private byte[] _compressBuffer;
    private long _fileOffset;
    private long _totalBytes;
    private int _chunkPos;
    private int _chunkCount;
    private uint _chainHash;
    private bool _committed;
    private bool _disposed;

    internal DatabaseFileSpool(
        DatabaseFileStore store,
        IStorageDevice device,
        string tempFileName,
        string name,
        bool compress,
        bool flushToDisk)
    {
        _store = store;
        _device = device;
        _tempFileName = tempFileName;
        _name = name;
        _compress = compress;
        _flushToDisk = flushToDisk;
        _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        _chunkBuffer = BufferLease.ByteArrayPool.Rent(ChunkSize);
        _compressBuffer = compress
            ? BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(ChunkSize))
            : [];

        try
        {
            _file = _device.OpenFile(_tempFileName, writable: true, truncate: true);
            Span<byte> placeholder = stackalloc byte[HeaderSize];
            placeholder.Clear();
            _file.WriteAt(0L, placeholder);
            _fileOffset = HeaderSize;
            _chainHash = 2166136261U;
        }
        catch
        {
            this.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Appends <paramref name="source"/> bytes to the spooled upload stream.
    /// </summary>
    /// <param name="source">The bytes to append.</param>
    public void Write(ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_committed)
        {
            throw new InvalidOperationException("Cannot write to a DatabaseFileSpool after Commit has been called.");
        }

        if (source.IsEmpty)
        {
            return;
        }

        _sha256.AppendData(source);
        _totalBytes += source.Length;

        if (!_compress)
        {
            _chainHash = XxHash32.Compute(source, _chainHash);
            _file!.WriteAt(_fileOffset, source);
            _fileOffset += source.Length;
            return;
        }

        while (!source.IsEmpty)
        {
            if (_chunkPos == ChunkSize)
            {
                this.FlushCompressedChunk();
            }

            int copyLen = Math.Min(source.Length, ChunkSize - _chunkPos);
            source[..copyLen].CopyTo(_chunkBuffer.AsSpan(_chunkPos, copyLen));
            _chunkPos += copyLen;
            source = source[copyLen..];
        }
    }

    /// <summary>
    /// Finalizes the content hash, flushes the file to storage, deduplicates if already present,
    /// and registers metadata in <see cref="StoredFileRow"/>.
    /// </summary>
    /// <returns>The content-addressed <see cref="BlobId"/>.</returns>
    public BlobId Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_committed)
        {
            throw new InvalidOperationException("DatabaseFileSpool has already been committed.");
        }

        if (_compress && _chunkPos > 0)
        {
            this.FlushCompressedChunk();
        }

        Span<byte> digest = stackalloc byte[Bytes32.Size];
        _ = _sha256.GetHashAndReset(digest);
        BlobId blobId = new(new Bytes32(digest));

        Span<byte> hdr = stackalloc byte[HeaderSize];
        FileMagic.CopyTo(hdr[..6]);
        hdr[6] = FormatVersion;
        hdr[7] = _compress ? FlagCompressedChunked : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(hdr.Slice(8, 8), _totalBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(16, 4), _chainHash);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(20, 4), _chunkCount);

        _file!.WriteAt(0L, hdr);
        _file.Flush(flushToDisk: _flushToDisk);
        long storedBytes = _file.Length;
        _file.Dispose();
        _file = null;

        _store.CompleteSpool(_tempFileName, blobId, _totalBytes, storedBytes, _compress, _name);
        _committed = true;
        _store.ReleaseSpool(_tempFileName);
        return blobId;
    }

    /// <inheritdoc/>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Best-effort temp spool cleanup in Dispose.")]
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _file?.Dispose();
        _file = null;
        _sha256.Dispose();

        if (_chunkBuffer.Length > 0)
        {
            BufferLease.ByteArrayPool.Return(_chunkBuffer);
            _chunkBuffer = [];
        }

        if (_compressBuffer.Length > 0)
        {
            BufferLease.ByteArrayPool.Return(_compressBuffer);
            _compressBuffer = [];
        }

        if (!_committed)
        {
            try
            {
                _device.DeleteFile(_tempFileName);
            }
            catch
            {
            }
        }

        _store.ReleaseSpool(_tempFileName);
    }

    private void FlushCompressedChunk()
    {
        if (_chunkPos == 0)
        {
            return;
        }

        _fileOffset = Lz4ChunkCodec.WriteChunkFrame(
            _file!,
            _fileOffset,
            _chunkBuffer.AsSpan(0, _chunkPos),
            _compressBuffer,
            allowCompression: true,
            ref _chainHash,
            out _);
        _chunkCount++;
        _chunkPos = 0;
    }
}
