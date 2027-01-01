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
    private readonly SnapshotDirectory _directory;
    private readonly List<byte> _tableHead = [];
    private bool _writesTableHead;
    private bool _hasTable;
    private long _chunkStart;
    private long _rowsStart;
    private int _firstPageBlock;
    private int _pageSlotCapacity;
    private int _firstRow = -1;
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
            _directory = new SnapshotDirectory(hdr);
            _file.WriteAt(0L, hdr);
            _fileOffset = HeaderSize;
        }
        catch
        {
            this.Dispose();
            throw;
        }
    }

    /// <summary>Starts the next table. What is written until <see cref="BeginRows"/> is its head.</summary>
    public void BeginTable()
    {
        this.EndTable();
        _hasTable = true;
        _writesTableHead = true;
        _firstPageBlock = _directory.PageBlocks.Count;
    }

    /// <summary>Ends the head of a table.</summary>
    /// <param name="pageSlotCapacity">The slots per page, or zero when the rows follow one by one.</param>
    public void BeginRows(int pageSlotCapacity = 0)
    {
        _writesTableHead = false;
        _rowsStart = _chunkStart + _pos;
        _pageSlotCapacity = pageSlotCapacity;
    }

    /// <summary>Notes that a row starts at the current position.</summary>
    public void BeginRow()
    {
        if (_pos == ChunkSize)
        {
            this.FlushChunk();
        }

        if (_firstRow < 0)
        {
            _firstRow = _pos;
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
        if (_writesTableHead)
        {
            _tableHead.AddRange(source);
        }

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

    /// <summary>Appends the block of a table page, which a rescue open can also find without the page list of the table.</summary>
    public long AppendPageBlock(uint pageId, ReadOnlySpan<byte> block, out uint hash)
    {
        long offset = this.AppendBlock(block, out hash);
        _directory.AddPageBlock(new SnapshotDirectory.PageBlock(offset, block.Length, hash, pageId));
        return offset;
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

        this.EndTable();
        this.FlushChunk();

        Span<byte> eof = stackalloc byte[ChunkHeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(eof[..4], 0);
        BinaryPrimitives.WriteInt32LittleEndian(eof.Slice(4, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(eof.Slice(8, 4), _chainHash);
        _file.WriteAt(_fileOffset, eof);
        _fileOffset += ChunkHeaderSize;
        _directory.Write(_file, _fileOffset);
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

    private void EndTable()
    {
        if (!_hasTable)
        {
            return;
        }

        _hasTable = false;
        _directory.AddTable(new SnapshotDirectory.Table(
            [.. _tableHead],
            _rowsStart,
            _chunkStart + _pos,
            _firstPageBlock,
            _directory.PageBlocks.Count - _firstPageBlock,
            _pageSlotCapacity));
        _tableHead.Clear();
    }

    private void FlushChunk()
    {
        if (_pos == 0)
        {
            return;
        }

        long frameOffset = _fileOffset;
        _fileOffset = Lz4ChunkCodec.WriteChunkFrame(
            _file,
            frameOffset,
            _buffer.AsSpan(0, _pos),
            _compressBuffer,
            _compress,
            ref _chainHash,
            out uint chunkHash);
        int storedLength = (int)(_fileOffset - frameOffset) - ChunkHeaderSize;
        _directory.AddChunk(new SnapshotDirectory.Chunk(frameOffset, storedLength, _pos, chunkHash, _firstRow));
        _chunkStart += _pos;
        _firstRow = -1;
        _pos = 0;
    }
}
