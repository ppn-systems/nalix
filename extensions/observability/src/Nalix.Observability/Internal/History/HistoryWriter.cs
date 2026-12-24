// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Appends one sample per tick to the day file: every known value in a FULL sample, otherwise only those that
/// changed or stopped being known since the previous one (see <see cref="HistoryFormat"/>).
/// </summary>
/// <remarks>
/// Not thread-safe; the recorder calls it from a single non-reentrant recurring job. Column lookups go through a
/// span-keyed alternate lookup, so known metrics cost no allocation per sample.
/// </remarks>
internal sealed class HistoryWriter : IDisposable
{
    private readonly string _directory;
    private readonly Dictionary<string, ushort> _columns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ushort>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    // By column id, as stored: what the file says now, and what the open sample has written. NaN: not known.
    private double[] _last = new double[64];
    private double[] _current = new double[64];
    private int _idLimit;
    private byte[] _buffer = new byte[4096];
    private readonly List<int> _wide = [];
    private int _length;
    private long _sampleTime;
    private long _sampleClock;
    private bool _full;
    private int _sinceFull;

    // The monotonic time of the last written sample, advanced by exactly the elapsed values written.
    private long? _writtenClock;
    private FileStream? _file;
    private DateOnly _day;

    // Set by Begin, cleared once End has written the sample. Still set at the next Begin means the previous sample
    // failed between the two: its new columns and values are in memory but not (or only partly) in the file.
    private bool _sampleOpen;

    public HistoryWriter(string directory)
    {
        _directory = directory;
        _lookup = _columns.GetAlternateLookup<ReadOnlySpan<char>>();
        Array.Fill(_last, double.NaN);
        Array.Fill(_current, double.NaN);
    }

    /// <summary>Gets the size of the current day file in bytes.</summary>
    public long FileLength => _file?.Length ?? 0;

    /// <summary>Starts a sample for a caller whose wall clock never jumps: it doubles as the monotonic clock.</summary>
    public void Begin(long unixMs) => this.Begin(unixMs, unixMs);

    /// <summary>Starts a sample at <paramref name="unixMs"/>, rolling to a new day file when the UTC date changed.</summary>
    /// <param name="unixMs">The wall clock time of the sample, Unix milliseconds.</param>
    /// <param name="monotonicMs">The same moment on a monotonic clock, in milliseconds.</param>
    public void Begin(long unixMs, long monotonicMs)
    {
        DateOnly day = HistoryFormat.DayOf(unixMs);
        if (_file is null || day != _day || _sampleOpen)
        {
            // After a failed sample, reopening re-reads the columns the file really has, forgets values it never
            // got and cuts off a torn record, so this sample writes everything again.
            OPEN(day);
        }

        _sampleOpen = true;

        // Column definitions found during this sample are buffered first, so they precede the sample record.
        _length = 0;
        _sampleTime = unixMs;
        _sampleClock = monotonicMs;
    }

    /// <summary>
    /// Records a value for this sample. A metric that is not recorded before <see cref="End"/>, or whose value is
    /// not finite, is not known in this sample.
    /// </summary>
    public void Write(ReadOnlySpan<char> name, double value)
    {
        if (!_lookup.TryGetValue(name, out ushort id))
        {
            if (_idLimit >= HistoryFormat.MaxColumns || Encoding.UTF8.GetByteCount(name) > HistoryFormat.MaxNameBytes)
            {
                return;
            }

            id = (ushort)_idLimit;
            string key = new(name);
            _columns.Add(key, id);
            APPEND_COLUMN(id, key);
            RESERVE(id);
        }

        _current[id] = !double.IsFinite(value) ? double.NaN : HistoryFormat.IsWide(value) ? value : (float)value;
    }

    /// <summary>Writes the buffered column definitions and the sample record in one write call.</summary>
    public void End()
    {
        // At least 1 after the first sample of the run, even if the clock has not moved.
        uint elapsed = _writtenClock is long written ? (uint)Math.Clamp(_sampleClock - written, 1, uint.MaxValue) : 0;

        ENSURE(HistoryFormat.Sample2HeaderSize + (_idLimit * HistoryFormat.WidePairSize));
        Span<byte> span = _buffer.AsSpan(_length);
        int offset = HistoryFormat.Sample2HeaderSize;
        int narrow = 0;
        _wide.Clear();
        for (int id = 0; id < _idLimit; id++)
        {
            double value = _current[id];
            _current[id] = double.NaN;

            // A FULL sample lists what is known; any other lists what differs, NaN for what is no longer known.
            bool listed = _full ? !double.IsNaN(value) : BitConverter.DoubleToInt64Bits(value) != BitConverter.DoubleToInt64Bits(_last[id]);
            _last[id] = value;
            if (!listed)
            {
                continue;
            }

            if (HistoryFormat.IsWide(value))
            {
                _wide.Add(id);
                continue;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], (ushort)id);
            BinaryPrimitives.WriteSingleLittleEndian(span[(offset + 2)..], (float)value);
            offset += HistoryFormat.PairSize;
            narrow++;
        }

        foreach (int id in _wide)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(span[offset..], (ushort)id);
            BinaryPrimitives.WriteDoubleLittleEndian(span[(offset + 2)..], _last[id]);
            offset += HistoryFormat.WidePairSize;
        }

        span[0] = HistoryFormat.Sample2Record;
        span[1] = _full ? HistoryFormat.FullFlag : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(span[2..], _sampleTime);
        BinaryPrimitives.WriteUInt32LittleEndian(span[10..], elapsed);
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], (ushort)narrow);
        BinaryPrimitives.WriteUInt16LittleEndian(span[16..], (ushort)_wide.Count);
        _length += offset;

        if (_file is not null)
        {
            _file.Write(_buffer, 0, _length);
            _file.Flush();

            // Only a sample that reached the file counts for the next elapsed value and FULL record.
            _writtenClock = _writtenClock is long previous ? previous + elapsed : _sampleClock;
            _sinceFull = _full ? 1 : _sinceFull + 1;
            _full = _sinceFull >= HistoryFormat.FullInterval;
        }

        _length = 0;
        _sampleOpen = false;
    }

    public void Dispose()
    {
        _file?.Dispose();
        _file = null;
    }

    private void OPEN(DateOnly day)
    {
        _file?.Dispose();
        _ = Directory.CreateDirectory(_directory);
        string path = Path.Combine(_directory, HistoryFormat.FileName(day));

        // A file left by an earlier run on the same day is continued: its column table is re-read so ids stay
        // consistent and the day remains one file.
        _columns.Clear();
        _idLimit = 0;
        bool exists = File.Exists(path) && new FileInfo(path).Length >= HistoryFormat.Magic.Length;
        long end = exists ? LOAD_COLUMNS(path) : 0;
        if (end < 0)
        {
            // Not a history file (for example zero-filled by a crash before its first flush): readers reject it
            // without the magic, so appending to it would hide every new record. Start the day file over.
            _columns.Clear();
            _idLimit = 0;
            exists = false;
            end = 0;
        }

        // A torn record left by a crash is cut off; appending after it would hide every later record from readers.
        _file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, bufferSize: 1, FileOptions.None);
        if (end >= 0)
        {
            _file.SetLength(end);
        }

        _ = _file.Seek(0, SeekOrigin.End);
        if (!exists)
        {
            _file.Write(HistoryFormat.Magic);
        }

        // What the file already holds is not carried over: the first sample is FULL and says it all again.
        Array.Fill(_last, double.NaN);
        Array.Fill(_current, double.NaN);
        _full = true;
        _day = day;
    }

    // Returns the end of the last complete record, or -1 when the file is not a history file.
    private long LOAD_COLUMNS(string path)
    {
        using HistoryReader reader = new(path);
        while (reader.Next())
        {
            if (reader.Kind == HistoryFormat.ColumnRecord && reader.ColumnId < HistoryFormat.MaxColumns &&
                _columns.TryAdd(reader.ColumnName, reader.ColumnId))
            {
                RESERVE(reader.ColumnId);
            }
        }

        return reader.IsValid ? reader.Position : -1;
    }

    // Makes room for column `id` and counts it in.
    private void RESERVE(int id)
    {
        if (id >= _last.Length)
        {
            int length = _last.Length;
            int size = Math.Max(length * 2, id + 1);
            Array.Resize(ref _last, size);
            Array.Resize(ref _current, size);
            Array.Fill(_last, double.NaN, length, size - length);
            Array.Fill(_current, double.NaN, length, size - length);
        }

        _idLimit = Math.Max(_idLimit, id + 1);
    }

    private void APPEND_COLUMN(ushort id, string name)
    {
        int byteCount = Encoding.UTF8.GetByteCount(name);
        ENSURE(1 + sizeof(ushort) + 1 + byteCount);
        Span<byte> span = _buffer.AsSpan(_length);
        span[0] = HistoryFormat.ColumnRecord;
        BinaryPrimitives.WriteUInt16LittleEndian(span[1..], id);
        span[3] = (byte)byteCount;
        _ = Encoding.UTF8.GetBytes(name, span[4..]);
        _length += 4 + byteCount;
    }

    private void ENSURE(int extra)
    {
        if (_length + extra > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + extra));
        }
    }
}
