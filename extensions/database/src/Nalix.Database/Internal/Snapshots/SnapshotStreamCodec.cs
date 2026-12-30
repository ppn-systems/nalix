// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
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
    private const byte SnapshotVersion = 2;
    private const byte ChecksumAlgXxHash32 = 1;

    private static ReadOnlySpan<byte> SnapshotMagic => "NLXSNP"u8;

    private readonly IStorageFile _file;
    private byte[] _buffer;
    private long _fileOffset;
    private int _pos;
    private uint _chainHash;
    private bool _disposed;

    public SnapshotChunkWriter(IStorageFile file, LogSequenceNumber lsn, int persistentTableCount)
    {
        ArgumentNullException.ThrowIfNull(file);

        _file = file;
        _buffer = BufferLease.ByteArrayPool.Rent(ChunkSize);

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

        Span<byte> eof = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(eof[..4], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(eof.Slice(4, 4), _chainHash);
        _file.WriteAt(_fileOffset, eof);
        _fileOffset += 8;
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
    }

    private void FlushChunk()
    {
        if (_pos == 0)
        {
            return;
        }

        ReadOnlySpan<byte> payload = _buffer.AsSpan(0, _pos);
        uint chunkHash = XxHash32.Compute(payload);
        _chainHash = XxHash32.Compute(payload, _chainHash);

        Span<byte> chunkHdr = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(chunkHdr[..4], _pos);
        BinaryPrimitives.WriteUInt32LittleEndian(chunkHdr.Slice(4, 4), chunkHash);

        _file.WriteAt(_fileOffset, chunkHdr);
        _fileOffset += 8;
        _file.WriteAt(_fileOffset, payload);
        _fileOffset += _pos;
        _pos = 0;
    }
}

internal sealed class SnapshotChunkReader : IDisposable
{
    private const int HeaderSize = SnapshotChunkWriter.HeaderSize;
    private const int ChunkSize = SnapshotChunkWriter.ChunkSize;
    private const byte SnapshotVersion = 2;
    private const byte ChecksumAlgXxHash32 = 1;

    private static ReadOnlySpan<byte> SnapshotMagic => "NLXSNP"u8;

    private readonly IStorageFile _file;
    private readonly string _fileName;
    private byte[] _buffer;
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

        Span<byte> hdr = stackalloc byte[HeaderSize];
        int read = _file.ReadAt(0L, hdr);
        if (read != HeaderSize ||
            !hdr[..6].SequenceEqual(SnapshotMagic) ||
            hdr[6] != SnapshotVersion ||
            hdr[7] != ChecksumAlgXxHash32)
        {
            BufferLease.ByteArrayPool.Return(_buffer);
            _buffer = [];
            throw new DatabaseCorruptionException($"Snapshot '{fileName}' has an invalid or unsupported header.");
        }

        _chainHash = XxHash32.Compute(hdr);
        this.Lsn = new LogSequenceNumber(BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(8, 8)));
        this.PersistentTableCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(16, 4));
        if (this.PersistentTableCount < 0)
        {
            BufferLease.ByteArrayPool.Return(_buffer);
            _buffer = [];
            throw new DatabaseCorruptionException($"Snapshot '{fileName}' has a negative table count.");
        }

        _fileOffset = HeaderSize;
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

    public void ReadExact(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        while (!destination.IsEmpty)
        {
            if (_chunkPos == _chunkLen)
            {
                if (!this.LoadNextChunk())
                {
                    throw new DatabaseCorruptionException($"Snapshot '{_fileName}' ended unexpectedly.");
                }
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
    }

    private bool LoadNextChunk()
    {
        if (_eof)
        {
            return false;
        }

        Span<byte> chunkHdr = stackalloc byte[8];
        int hdrRead = _file.ReadAt(_fileOffset, chunkHdr);
        if (hdrRead != 8)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has a truncated chunk header.");
        }

        _fileOffset += 8;
        int len = BinaryPrimitives.ReadInt32LittleEndian(chunkHdr[..4]);
        uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(chunkHdr.Slice(4, 4));

        if (len == 0)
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

        if (len < 0 || len > ChunkSize)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has invalid chunk length {len}.");
        }

        int read = _file.ReadAt(_fileOffset, _buffer.AsSpan(0, len));
        if (read != len)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' has a truncated chunk payload.");
        }

        _fileOffset += len;
        ReadOnlySpan<byte> payload = _buffer.AsSpan(0, len);
        uint actualChunkHash = XxHash32.Compute(payload);
        if (actualChunkHash != expectedHash)
        {
            throw new DatabaseCorruptionException($"Snapshot '{_fileName}' chunk failed XxHash32 integrity check.");
        }

        _chainHash = XxHash32.Compute(payload, _chainHash);
        _chunkLen = len;
        _chunkPos = 0;
        return true;
    }
}
