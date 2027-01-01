// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;
using Nalix.Codec.LZ4;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Snapshots;

internal sealed class SnapshotChunkWriter : IDisposable
{
    internal const int HeaderSize = 24;
    internal const int ChunkSize = Lz4ChunkCodec.ChunkSize;
    internal const int ChunkHeaderSize = Lz4ChunkCodec.ChunkHeaderSize;
    internal const byte SnapshotVersion = 1;
    internal const byte ChecksumAlgXxHash32 = 1;

    /// <summary>
    /// Raw length stored in the frame header of a page block. Block frames sit between ordinary chunks, are skipped by
    /// sequential readers, and are addressed directly (offset, length, XxHash32) from the table's page directory.
    /// </summary>
    internal const int BlockFrameMarker = -1;

    internal static ReadOnlySpan<byte> SnapshotMagic => "NLXSNP"u8;

    private readonly IStorageFile _file;
    private readonly bool _compress;
    private byte[] _buffer;
    private byte[] _compressBuffer;
    private long _fileOffset;
    private int _pos;
    private uint _chainHash;
    private bool _disposed;

    public bool Compress => _compress;

    public SnapshotChunkWriter(IStorageFile file, LogSequenceNumber lsn, int persistentTableCount, bool compress, int schemaVersion)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentOutOfRangeException.ThrowIfNegative(schemaVersion);

        _file = file;
        _compress = compress;
        _buffer = BufferLease.ByteArrayPool.Rent(ChunkSize);
        _compressBuffer = compress
            ? BufferLease.ByteArrayPool.Rent(LZ4BlockEncoder.GetMaxLength(ChunkSize))
            : [];

        try
        {
            Span<byte> hdr = stackalloc byte[HeaderSize];
            SnapshotMagic.CopyTo(hdr[..6]);
            hdr[6] = SnapshotVersion;
            hdr[7] = ChecksumAlgXxHash32;
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), lsn.Value);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(16, 4), persistentTableCount);
            BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(20, 4), schemaVersion);

            _chainHash = XxHash32.Compute(hdr);
            _file.WriteAt(0L, hdr);
            _fileOffset = HeaderSize;
        }
        catch
        {
            this.Dispose();
            throw;
        }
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

    /// <summary>
    /// Appends an opaque page block as its own frame and returns the file offset of the block payload.
    /// Stream bytes buffered so far keep their order: blocks are invisible to the sequential stream.
    /// </summary>
    public long AppendBlock(ReadOnlySpan<byte> block, out uint hash)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (block.IsEmpty)
        {
            throw new ArgumentException("A page block cannot be empty.", nameof(block));
        }

        hash = XxHash32.Compute(block);
        Span<byte> frame = stackalloc byte[ChunkHeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(frame[..4], block.Length);
        BinaryPrimitives.WriteInt32LittleEndian(frame.Slice(4, 4), BlockFrameMarker);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(8, 4), hash);
        _file.WriteAt(_fileOffset, frame);
        _fileOffset += ChunkHeaderSize;

        long payloadOffset = _fileOffset;
        _file.WriteAt(payloadOffset, block);
        _fileOffset += block.Length;
        return payloadOffset;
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

        _fileOffset = Lz4ChunkCodec.WriteChunkFrame(
            _file,
            _fileOffset,
            _buffer.AsSpan(0, _pos),
            _compressBuffer,
            _compress,
            ref _chainHash);
        _pos = 0;
    }
}
