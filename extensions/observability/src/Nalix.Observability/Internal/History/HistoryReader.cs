// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Streams the records of one history file through a pooled 64 KiB buffer, from its start or from any record.
/// </summary>
/// <remarks>
/// Memory stays constant regardless of file size. The file is opened with <see cref="FileShare.ReadWrite"/> so it
/// can be read while the recorder appends; a torn record at the tail simply ends the iteration.
/// </remarks>
internal sealed class HistoryReader : IDisposable
{
    private const int BufferSize = 64 * 1024;

    private readonly FileStream _stream;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private int _record;
    private int _recordLength;
    private bool _eof;

    public HistoryReader(string path)
    {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
        _buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        IsValid = ENSURE(HistoryFormat.Magic.Length) && _buffer.AsSpan(_start, HistoryFormat.Magic.Length).SequenceEqual(HistoryFormat.Magic);
        _start += HistoryFormat.Magic.Length;
    }

    /// <summary>Gets a value indicating whether the file starts with the expected magic.</summary>
    public bool IsValid { get; }

    /// <summary>Gets the byte offset just past the last complete record read, where a torn tail would begin.</summary>
    public long Position => _stream.Position - (_end - _start);

    /// <summary>Gets the byte offset of the current record.</summary>
    public long Offset => this.Position - _recordLength;

    /// <summary>Gets the length of the file.</summary>
    public long Length => _stream.Length;

    /// <summary>Gets the last write time of the file.</summary>
    public DateTime Written => File.GetLastWriteTimeUtc(_stream.SafeFileHandle);

    /// <summary>Gets the tag of the current record.</summary>
    public byte Kind { get; private set; }

    /// <summary>Gets the current column record, valid until <see cref="Next"/>.</summary>
    public ColumnRecord Column => new(_buffer.AsSpan(_record, _recordLength));

    /// <summary>Gets the current sample record, valid until <see cref="Next"/>.</summary>
    public SampleRecord Sample => new(_buffer.AsSpan(_record, _recordLength));

    /// <summary>Advances to the next complete record.</summary>
    /// <returns><see langword="false"/> at the end of the file, at a torn tail, or on an unknown record.</returns>
    public bool Next()
    {
        if (!IsValid || !ENSURE(1))
        {
            return false;
        }

        byte kind = _buffer[_start];
        int header = kind switch
        {
            HistoryFormat.ColumnTag => ColumnRecord.HeaderSize,
            HistoryFormat.OldSampleTag or HistoryFormat.SampleTag => SampleRecord.HeaderSizeOf(kind),
            _ => 0,
        };

        if (header == 0 || !ENSURE(header))
        {
            return false;
        }

        ReadOnlySpan<byte> head = _buffer.AsSpan(_start, header);
        int length = kind == HistoryFormat.ColumnTag ? ColumnRecord.LengthOf(head) : SampleRecord.LengthOf(head);
        if (!ENSURE(length))
        {
            return false;
        }

        this.Kind = kind;
        _record = _start;
        _recordLength = length;
        _start += length;
        return true;
    }

    /// <summary>Continues with the record that starts at <paramref name="offset"/>.</summary>
    public void Seek(long offset)
    {
        _stream.Position = offset;
        _start = 0;
        _end = 0;
        _eof = false;
    }

    /// <summary>A hash, for this process only, of the up to 4 KiB of the file before <paramref name="offset"/>.</summary>
    public int HashBefore(long offset)
    {
        Span<byte> bytes = stackalloc byte[(int)Math.Min(offset, 4096)];
        int read = 0;
        while (read < bytes.Length)
        {
            int count = RandomAccess.Read(_stream.SafeFileHandle, bytes[read..], offset - bytes.Length + read);
            if (count == 0)
            {
                break;
            }

            read += count;
        }

        HashCode hash = default;
        hash.AddBytes(bytes[..read]);
        return hash.ToHashCode();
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
