// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Snapshots;

internal sealed class SnapshotChunkReader : IDisposable
{
    private readonly IStorageFile _file;
    private readonly string _fileName;
    private readonly Func<SnapshotPageSource>? _pageSourceFactory;
    private SnapshotPageSource? _pageSource;
    private byte[] _buffer;
    private byte[] _compressedBuffer;
    private long _fileOffset;
    private int _chunkLen;
    private int _chunkPos;
    private uint _chainHash;
    private bool _eof;
    private bool _disposed;

    public LogSequenceNumber Lsn { get; }

    public int PersistentTableCount { get; }

    public int SchemaVersion { get; }

    /// <summary>
    /// Gets the file offset of the chunk that was being read when the last read was attempted.
    /// </summary>
    public long CurrentChunkOffset { get; private set; }

    /// <summary>
    /// Gets the name of the snapshot file being read.
    /// </summary>
    public string FileName => _fileName;

    /// <summary>
    /// Gets the page source (a second, long-lived handle on this snapshot) that Tiered tables adopt to fault pages from.
    /// The reader owns one reference and releases it when disposed; tables take their own with <see cref="SnapshotPageSource.AddRef"/>.
    /// </summary>
    public SnapshotPageSource PageSource
        => _pageSource ??= _pageSourceFactory?.Invoke()
            ?? throw new InvalidOperationException("This snapshot reader cannot provide page sources.");

    public SnapshotChunkReader(IStorageFile file, string fileName, Func<SnapshotPageSource>? pageSourceFactory = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        _file = file;
        _fileName = fileName;
        _pageSourceFactory = pageSourceFactory;
        _buffer = BufferLease.ByteArrayPool.Rent(SnapshotChunkWriter.ChunkSize);
        _compressedBuffer = BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(SnapshotChunkWriter.ChunkSize));

        try
        {
            Span<byte> hdr = stackalloc byte[SnapshotChunkWriter.HeaderSize];
            int read = _file.ReadAt(0L, hdr);
            if (read != SnapshotChunkWriter.HeaderSize ||
                !hdr[..6].SequenceEqual(SnapshotChunkWriter.SnapshotMagic) ||
                hdr[6] != SnapshotChunkWriter.SnapshotVersion ||
                hdr[7] != SnapshotChunkWriter.ChecksumAlgXxHash32)
            {
                throw new DatabaseCorruptionException($"Snapshot '{fileName}' has an invalid or unsupported header.");
            }

            _chainHash = XxHash32.Compute(hdr);
            this.Lsn = new LogSequenceNumber(BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(8, 8)));
            this.PersistentTableCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(16, 4));
            this.SchemaVersion = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(20, 4));
            if (this.PersistentTableCount < 0 || this.SchemaVersion < 0)
            {
                throw new DatabaseCorruptionException($"Snapshot '{fileName}' has invalid header metadata.");
            }

            _fileOffset = SnapshotChunkWriter.HeaderSize;
        }
        catch
        {
            this.ReturnBuffers();
            throw;
        }
    }

    public byte ReadByte()
    {
        Span<byte> tmp = stackalloc byte[1];
        this.ReadExact(tmp);
        return tmp[0];
    }

    public ushort ReadUInt16()
    {
        Span<byte> tmp = stackalloc byte[sizeof(ushort)];
        this.ReadExact(tmp);
        return BinaryPrimitives.ReadUInt16LittleEndian(tmp);
    }

    public uint ReadUInt32()
    {
        Span<byte> tmp = stackalloc byte[sizeof(uint)];
        this.ReadExact(tmp);
        return BinaryPrimitives.ReadUInt32LittleEndian(tmp);
    }

    public int ReadInt32()
    {
        Span<byte> tmp = stackalloc byte[sizeof(int)];
        this.ReadExact(tmp);
        return BinaryPrimitives.ReadInt32LittleEndian(tmp);
    }

    public ulong ReadUInt64()
    {
        Span<byte> tmp = stackalloc byte[sizeof(ulong)];
        this.ReadExact(tmp);
        return BinaryPrimitives.ReadUInt64LittleEndian(tmp);
    }

    public string ReadString()
    {
        int byteCount = this.ReadInt32();
        if (byteCount < 0)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' contains negative string length.");
        }

        if (byteCount == 0)
        {
            return string.Empty;
        }

        byte[] rented = BufferLease.ByteArrayPool.Rent(byteCount);
        try
        {
            Span<byte> span = rented.AsSpan(0, byteCount);
            this.ReadExact(span);
            return Encoding.UTF8.GetString(span);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rented);
        }
    }

    public void ReadExact(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (!destination.IsEmpty)
        {
            if (_chunkPos == _chunkLen && !this.LoadNextChunk())
            {
                throw new DatabaseCorruptionException($"Snapshot '{_fileName}' ended unexpectedly.");
            }

            int copyLen = Math.Min(destination.Length, _chunkLen - _chunkPos);
            _buffer.AsSpan(_chunkPos, copyLen).CopyTo(destination[..copyLen]);
            _chunkPos += copyLen;
            destination = destination[copyLen..];
        }
    }

    public void SkipBytes(int byteCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (byteCount < 0)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' contains negative payload length.");
        }

        int remaining = byteCount;
        while (remaining > 0)
        {
            if (_chunkPos == _chunkLen && !this.LoadNextChunk())
            {
                throw new DatabaseCorruptionException($"Snapshot '{_fileName}' ended unexpectedly while skipping bytes.");
            }

            int skipLen = Math.Min(remaining, _chunkLen - _chunkPos);
            _chunkPos += skipLen;
            remaining -= skipLen;
        }
    }

    public void VerifyEof()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_chunkPos != _chunkLen)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' contains unread trailing chunk data.");
        }

        if (!_eof && this.LoadNextChunk())
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' contains unexpected trailing chunks.");
        }
    }

    /// <summary>
    /// Reads the rest of the file to verify the checksum chain, which also covers the header.
    /// </summary>
    public void VerifyChain()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (this.LoadNextChunk())
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pageSource?.Release();
        _pageSource = null;
        this.ReturnBuffers();
    }

    private void ReturnBuffers()
    {
        if (_buffer.Length > 0)
        {
            BufferLease.ByteArrayPool.Return(_buffer);
            _buffer = [];
        }

        if (_compressedBuffer.Length > 0)
        {
            BufferLease.ByteArrayPool.Return(_compressedBuffer);
            _compressedBuffer = [];
        }
    }

    private bool LoadNextChunk()
    {
        if (_eof)
        {
            return false;
        }

        uint expectedHash;
        int storedLen;
        int uncompressedLen;
        while (true)
        {
            this.CurrentChunkOffset = _fileOffset;

            if (!Lz4ChunkCodec.TryReadChunkHeader(
                _file,
                _fileName,
                ref _fileOffset,
                out storedLen,
                out uncompressedLen,
                out expectedHash))
            {
                if (expectedHash != _chainHash)
                {
                    throw new DatabaseCorruptionException($"Snapshot '{_fileName}' failed final chain XxHash32 check.");
                }

                _eof = true;
                _chunkLen = 0;
                _chunkPos = 0;
                return false;
            }

            if (uncompressedLen != SnapshotChunkWriter.BlockFrameMarker)
            {
                break;
            }

            // A page block frame: addressed through the page directory, not part of the sequential stream.
            if (storedLen <= 0 || _fileOffset + storedLen > _file.Length)
            {
                throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has an invalid page block frame ({storedLen} bytes).");
            }

            _fileOffset += storedLen;
        }

        if (storedLen <= 0 || storedLen > _compressedBuffer.Length || uncompressedLen <= 0 || uncompressedLen > SnapshotChunkWriter.ChunkSize)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has invalid chunk lengths ({storedLen}/{uncompressedLen}).");
        }

        Lz4ChunkCodec.DecompressAndVerify(
            _file,
            _fileName,
            _fileOffset,
            storedLen,
            uncompressedLen,
            expectedHash,
            _buffer,
            _compressedBuffer);

        _fileOffset += storedLen;
        _chainHash = XxHash32.Compute(_buffer.AsSpan(0, uncompressedLen), _chainHash);
        _chunkLen = uncompressedLen;
        _chunkPos = 0;
        return true;
    }
}
