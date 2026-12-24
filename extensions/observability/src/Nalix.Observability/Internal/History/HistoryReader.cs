// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Streams the records of one history file through a pooled 64 KiB buffer.
/// </summary>
/// <remarks>
/// Memory stays constant regardless of file size. The file is opened with <see cref="FileShare.ReadWrite"/> so it
/// can be read while the recorder appends; a torn record at the tail simply ends the iteration.
/// </remarks>
internal sealed class HistoryReader : IDisposable
{
    private const int BufferSize = 64 * 1024;

    private readonly FileStream _stream;
    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    private int _start;
    private int _end;
    private int _pairsOffset;
    private int _narrowCount;
    private byte _flags;
    private bool _eof;

    public HistoryReader(string path)
    {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
        IsValid = ENSURE(HistoryFormat.Magic.Length) && _buffer.AsSpan(_start, HistoryFormat.Magic.Length).SequenceEqual(HistoryFormat.Magic);
        _start += HistoryFormat.Magic.Length;
    }

    /// <summary>Gets a value indicating whether the file starts with the expected magic.</summary>
    public bool IsValid { get; }

    /// <summary>Gets the byte offset just past the last complete record read, where a torn tail would begin.</summary>
    public long Position => _stream.Position - (_end - _start);

    /// <summary>Gets the kind of the current record.</summary>
    public byte Kind { get; private set; }

    /// <summary>Gets the id of the current column record.</summary>
    public ushort ColumnId { get; private set; }

    /// <summary>Gets the name of the current column record.</summary>
    public string ColumnName { get; private set; } = string.Empty;

    /// <summary>Gets the time of the current sample record, Unix milliseconds.</summary>
    public long SampleTime { get; private set; }

    /// <summary>Gets a value indicating whether the current record is a sample, of either kind.</summary>
    public bool IsSample => this.Kind is HistoryFormat.SampleRecord or HistoryFormat.Sample2Record;

    /// <summary>Gets a value indicating whether the current sample lists every metric known at its time.</summary>
    public bool IsFull => this.IsSample && (_flags & HistoryFormat.FullFlag) != 0;

    /// <summary>Gets the monotonic milliseconds since the previous sample of the same run; 0 when not recorded.</summary>
    public uint Elapsed { get; private set; }

    /// <summary>Gets the number of (id, value) pairs in the current sample record.</summary>
    public int PairCount { get; private set; }

    /// <summary>Gets the raw (id:u16, value:f32) pairs of the current sample record, valid until <see cref="Next"/>.</summary>
    public ReadOnlySpan<byte> NarrowPairs => _buffer.AsSpan(_pairsOffset, _narrowCount * HistoryFormat.PairSize);

    /// <summary>Gets the raw (id:u16, value:f64) pairs of the current sample record, valid until <see cref="Next"/>.</summary>
    public ReadOnlySpan<byte> WidePairs => _buffer.AsSpan(
        _pairsOffset + (_narrowCount * HistoryFormat.PairSize), (this.PairCount - _narrowCount) * HistoryFormat.WidePairSize);

    /// <summary>Reads pair <paramref name="index"/> of the current sample record, the narrow ones first.</summary>
    public (ushort Id, double Value) GetPair(int index)
    {
        if (index < _narrowCount)
        {
            ReadOnlySpan<byte> narrow = this.NarrowPairs[(index * HistoryFormat.PairSize)..];
            return (BinaryPrimitives.ReadUInt16LittleEndian(narrow), BinaryPrimitives.ReadSingleLittleEndian(narrow[2..]));
        }

        ReadOnlySpan<byte> wide = this.WidePairs[((index - _narrowCount) * HistoryFormat.WidePairSize)..];
        return (BinaryPrimitives.ReadUInt16LittleEndian(wide), BinaryPrimitives.ReadDoubleLittleEndian(wide[2..]));
    }

    /// <summary>Advances to the next complete record.</summary>
    /// <returns><see langword="false"/> at the end of the file, at a torn tail, or on an unknown record.</returns>
    public bool Next()
    {
        if (!IsValid || !ENSURE(1))
        {
            return false;
        }

        byte kind = _buffer[_start];
        switch (kind)
        {
            case HistoryFormat.ColumnRecord:
            {
                if (!ENSURE(4))
                {
                    return false;
                }

                int length = _buffer[_start + 3];
                if (!ENSURE(4 + length))
                {
                    return false;
                }

                this.ColumnId = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(_start + 1));
                this.ColumnName = Encoding.UTF8.GetString(_buffer, _start + 4, length);
                _start += 4 + length;
                break;
            }

            case HistoryFormat.SampleRecord:
            {
                if (!ENSURE(HistoryFormat.SampleHeaderSize))
                {
                    return false;
                }

                int count = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(_start + 9));
                int size = HistoryFormat.SampleHeaderSize + (count * HistoryFormat.PairSize);
                if (!ENSURE(size))
                {
                    return false;
                }

                this.SampleTime = BinaryPrimitives.ReadInt64LittleEndian(_buffer.AsSpan(_start + 1));
                this.PairCount = count;
                _narrowCount = count;
                _flags = 0;
                this.Elapsed = 0;
                _pairsOffset = _start + HistoryFormat.SampleHeaderSize;
                _start += size;
                break;
            }

            case HistoryFormat.Sample2Record:
            {
                if (!ENSURE(HistoryFormat.Sample2HeaderSize))
                {
                    return false;
                }

                int narrow = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(_start + 14));
                int wide = BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(_start + 16));
                int size = HistoryFormat.Sample2HeaderSize + (narrow * HistoryFormat.PairSize) + (wide * HistoryFormat.WidePairSize);
                if (!ENSURE(size))
                {
                    return false;
                }

                _flags = _buffer[_start + 1];
                this.SampleTime = BinaryPrimitives.ReadInt64LittleEndian(_buffer.AsSpan(_start + 2));
                this.Elapsed = BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(_start + 10));
                this.PairCount = narrow + wide;
                _narrowCount = narrow;
                _pairsOffset = _start + HistoryFormat.Sample2HeaderSize;
                _start += size;
                break;
            }

            default:
                return false;
        }

        this.Kind = kind;
        return true;
    }

    public void Dispose()
    {
        _stream.Dispose();
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
    }

    // Makes at least `count` unread bytes available from _start, compacting and refilling the buffer.
    private bool ENSURE(int count)
    {
        while (_end - _start < count)
        {
            if (_eof)
            {
                return false;
            }

            if (count > _buffer.Length)
            {
                byte[] larger = ArrayPool<byte>.Shared.Rent(count);
                _buffer.AsSpan(_start, _end - _start).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
                _end -= _start;
                _start = 0;
            }
            else if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }

            int read = _stream.Read(_buffer, _end, _buffer.Length - _end);
            if (read == 0)
            {
                _eof = true;
            }

            _end += read;
        }

        return true;
    }
}
