// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Snapshots;

internal sealed class SnapshotChunkWriter : IDisposable
{
    internal const int HeaderSize = 24;
    internal const int ChunkSize = 65536;
    internal const int ChunkHeaderSize = 12;
    private const byte SnapshotVersion = 3;
    private const byte ChecksumAlgXxHash32 = 1;
    private const int MinCompressBytes = 128;

    private static ReadOnlySpan<byte> SnapshotMagic => "NLXSNP"u8;

    private readonly IStorageFile _file;
    private readonly bool _compress;
    private byte[] _buffer;
    private byte[] _compressBuffer;
    private long _fileOffset;
    private int _pos;
    private uint _chainHash;
    private bool _disposed;

    public SnapshotChunkWriter(IStorageFile file, LogSequenceNumber lsn, int persistentTableCount, bool compress)
    {
        ArgumentNullException.ThrowIfNull(file);

        _file = file;
        _compress = compress;
        _buffer = BufferLease.ByteArrayPool.Rent(ChunkSize);
        _compressBuffer = compress
            ? BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(ChunkSize))
            : [];

        Span<byte> hdr = stackalloc byte[HeaderSize];
        SnapshotMagic.CopyTo(hdr[..6]);
        hdr[6] = SnapshotVersion;
        hdr[7] = ChecksumAlgXxHash32;
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), lsn.Value);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(16, 4), persistentTableCount);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(20, 4), 0);

        _chainHash = XxHash32.Compute(hdr);
        _file.WriteAt(0L, hdr);
        _fileOffset = HeaderSize;
    }

    public void WriteByte(byte value)
    {
        Span<byte> tmp = [value];
        this.WriteBytes(tmp);
    }

    public void WriteUInt16(ushort value)
    {
        Span<byte> tmp = stackalloc byte[sizeof(ushort)];
        BinaryPrimitives.WriteUInt16LittleEndian(tmp, value);
        this.WriteBytes(tmp);
    }

    public void WriteUInt32(uint value)
    {
        Span<byte> tmp = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(tmp, value);
        this.WriteBytes(tmp);
    }

    public void WriteInt32(int value)
    {
        Span<byte> tmp = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, value);
        this.WriteBytes(tmp);
    }

    public void WriteUInt64(ulong value)
    {
        Span<byte> tmp = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(tmp, value);
        this.WriteBytes(tmp);
    }

    public void WriteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int byteCount = Encoding.UTF8.GetByteCount(value);
        this.WriteInt32(byteCount);
        if (byteCount == 0)
        {
            return;
        }

        byte[] rented = BufferLease.ByteArrayPool.Rent(byteCount);
        try
        {
            _ = Encoding.UTF8.GetBytes(value.AsSpan(), rented.AsSpan(0, byteCount));
            this.WriteBytes(rented.AsSpan(0, byteCount));
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rented);
        }
    }

    public void WriteBytes(ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (!source.IsEmpty)
        {
            if (_pos == ChunkSize)
            {
                this.FlushChunk();
            }

            int copyLen = Math.Min(source.Length, ChunkSize - _pos);
            source[..copyLen].CopyTo(_buffer.AsSpan(_pos, copyLen));
            _pos += copyLen;
            source = source[copyLen..];
        }
    }

    public void Finish()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        this.FlushChunk();

        Span<byte> eof = stackalloc byte[ChunkHeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(eof[..4], 0);
        BinaryPrimitives.WriteInt32LittleEndian(eof.Slice(4, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(eof.Slice(8, 4), _chainHash);
        _file.WriteAt(_fileOffset, eof);
        _fileOffset += ChunkHeaderSize;
        _file.Flush(flushToDisk: true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_buffer.Length > 0)
        {
            BufferLease.ByteArrayPool.Return(_buffer);
            _buffer = [];
        }

        if (_compressBuffer.Length > 0)
        {
            BufferLease.ByteArrayPool.Return(_compressBuffer);
            _compressBuffer = [];
        }
    }

    private void FlushChunk()
    {
        if (_pos == 0)
        {
            return;
        }

        ReadOnlySpan<byte> uncompressed = _buffer.AsSpan(0, _pos);
        uint uncompressedHash = XxHash32.Compute(uncompressed);
        _chainHash = XxHash32.Compute(uncompressed, _chainHash);

        int storedLen = _pos;
        ReadOnlySpan<byte> storedSpan = uncompressed;

        if (_compress && _pos >= MinCompressBytes)
        {
            int encoded = LZ4Codec.Encode(uncompressed, _compressBuffer);
            if (encoded > 0 && encoded < _pos)
            {
                storedLen = encoded;
                storedSpan = _compressBuffer.AsSpan(0, encoded);
            }
        }

        Span<byte> chunkHdr = stackalloc byte[ChunkHeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(chunkHdr[..4], storedLen);
        BinaryPrimitives.WriteInt32LittleEndian(chunkHdr.Slice(4, 4), _pos);
        BinaryPrimitives.WriteUInt32LittleEndian(chunkHdr.Slice(8, 4), uncompressedHash);

        _file.WriteAt(_fileOffset, chunkHdr);
        _fileOffset += ChunkHeaderSize;
        _file.WriteAt(_fileOffset, storedSpan);
        _fileOffset += storedLen;
        _pos = 0;
    }
}

internal sealed class SnapshotChunkReader : IDisposable
{
    private const int HeaderSize = SnapshotChunkWriter.HeaderSize;
    private const int ChunkSize = SnapshotChunkWriter.ChunkSize;
    private const int ChunkHeaderSize = SnapshotChunkWriter.ChunkHeaderSize;
    private const byte SnapshotVersion = 3;
    private const byte ChecksumAlgXxHash32 = 1;

    private static ReadOnlySpan<byte> SnapshotMagic => "NLXSNP"u8;

    private readonly IStorageFile _file;
    private readonly string _fileName;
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

    public SnapshotChunkReader(IStorageFile file, string fileName)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        _file = file;
        _fileName = fileName;
        _buffer = BufferLease.ByteArrayPool.Rent(ChunkSize);
        _compressedBuffer = BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(ChunkSize));

        Span<byte> hdr = stackalloc byte[HeaderSize];
        int read = _file.ReadAt(0L, hdr);
        if (read != HeaderSize ||
            !hdr[..6].SequenceEqual(SnapshotMagic) ||
            hdr[6] != SnapshotVersion ||
            hdr[7] != ChecksumAlgXxHash32)
        {
            BufferLease.ByteArrayPool.Return(_buffer);
            BufferLease.ByteArrayPool.Return(_compressedBuffer);
            _buffer = [];
            _compressedBuffer = [];
            throw new DatabaseCorruptionException($"Snapshot '{fileName}' has an invalid or unsupported header.");
        }

        _chainHash = XxHash32.Compute(hdr);
        this.Lsn = new LogSequenceNumber(BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(8, 8)));
        this.PersistentTableCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(16, 4));
        if (this.PersistentTableCount < 0)
        {
            BufferLease.ByteArrayPool.Return(_buffer);
            BufferLease.ByteArrayPool.Return(_compressedBuffer);
            _buffer = [];
            _compressedBuffer = [];
            throw new DatabaseCorruptionException($"Snapshot '{fileName}' has a negative table count.");
        }

        _fileOffset = HeaderSize;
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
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

        Span<byte> chunkHdr = stackalloc byte[ChunkHeaderSize];
        int hdrRead = _file.ReadAt(_fileOffset, chunkHdr);
        if (hdrRead != ChunkHeaderSize)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has a truncated chunk header.");
        }

        _fileOffset += ChunkHeaderSize;
        int storedLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHdr[..4]);
        int uncompressedLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHdr.Slice(4, 4));
        uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.Slice(8, 4));

        if (storedLen == 0 && uncompressedLen == 0)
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

        if (storedLen <= 0 || storedLen > _compressedBuffer.Length || uncompressedLen <= 0 || uncompressedLen > ChunkSize)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has invalid chunk lengths ({storedLen}/{uncompressedLen}).");
        }

        if (storedLen == uncompressedLen)
        {
            int read = _file.ReadAt(_fileOffset, _buffer.AsSpan(0, uncompressedLen));
            if (read != uncompressedLen)
            {
                throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has a truncated chunk payload.");
            }
        }
        else
        {
            int read = _file.ReadAt(_fileOffset, _compressedBuffer.AsSpan(0, storedLen));
            if (read != storedLen)
            {
                throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has a truncated compressed chunk payload.");
            }

            if (!LZ4Codec.TryDecode(_compressedBuffer.AsSpan(0, storedLen), _buffer.AsSpan(0, uncompressedLen), out int decoded) ||
                decoded != uncompressedLen)
            {
                throw new DatabaseCorruptionException($"Snapshot '{_fileName}' failed LZ4 decompression.");
            }
        }

        _fileOffset += storedLen;
        ReadOnlySpan<byte> payload = _buffer.AsSpan(0, uncompressedLen);
        uint actualChunkHash = XxHash32.Compute(payload);
        if (actualChunkHash != expectedHash)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' chunk failed XxHash32 integrity check.");
        }

        _chainHash = XxHash32.Compute(payload, _chainHash);
        _chunkLen = uncompressedLen;
        _chunkPos = 0;
        return true;
    }
}
