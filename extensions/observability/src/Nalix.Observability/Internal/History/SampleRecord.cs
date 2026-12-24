// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The layout of the sample records (see <see cref="HistoryFormat"/>), as a view on the bytes of one: encodes
/// SAMPLE2 and decodes both SAMPLE2 and the older SAMPLE, which has narrow values only and no flags or elapsed.
/// </summary>
internal readonly ref struct SampleRecord
{
    private const int OldHeaderSize = 1 + sizeof(long) + sizeof(ushort);
    private const int NewHeaderSize = 2 + sizeof(long) + sizeof(uint) + (2 * sizeof(ushort));
    private const int NarrowSize = sizeof(ushort) + sizeof(float);
    private const int WideSize = sizeof(ushort) + sizeof(double);
    private const byte FullFlag = 0x01;

    private readonly ReadOnlySpan<byte> _narrow;
    private readonly ReadOnlySpan<byte> _wide;

    public SampleRecord(ReadOnlySpan<byte> record)
    {
        int header = HeaderSizeOf(record[0]);
        bool old = record[0] == HistoryFormat.OldSampleTag;
        this.IsFull = !old && (record[1] & FullFlag) != 0;
        this.Time = BinaryPrimitives.ReadInt64LittleEndian(record[(old ? 1 : 2)..]);
        this.Elapsed = old ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(record[10..]);
        int narrow = BinaryPrimitives.ReadUInt16LittleEndian(record[(old ? 9 : 14)..]) * NarrowSize;
        _narrow = record.Slice(header, narrow);
        _wide = record[(header + narrow)..];
    }

    /// <summary>Gets the wall clock time, Unix milliseconds.</summary>
    public long Time { get; }

    /// <summary>Gets the monotonic milliseconds since the previous sample of the same run; 0 when there is none.</summary>
    public uint Elapsed { get; }

    /// <summary>Gets a value indicating whether the sample lists every metric known at its time.</summary>
    public bool IsFull { get; }

    public int NarrowCount => (int)((uint)_narrow.Length / NarrowSize);

    public int WideCount => (int)((uint)_wide.Length / WideSize);

    public int Count => this.NarrowCount + this.WideCount;

    /// <summary>Gets a pair by position, the narrow ones first.</summary>
    public (ushort Column, MetricValue Value) this[int index]
        => index < this.NarrowCount
            ? (this.NarrowColumn(index), this.NarrowValue(index))
            : (this.WideColumn(index - this.NarrowCount), this.WideValue(index - this.NarrowCount));

    // Column and value are read apart, so a reader converts only the values it wants.
    public ushort NarrowColumn(int index) => BinaryPrimitives.ReadUInt16LittleEndian(_narrow[(index * NarrowSize)..]);

    public MetricValue NarrowValue(int index) => new(BinaryPrimitives.ReadSingleLittleEndian(_narrow[((index * NarrowSize) + 2)..]));

    public ushort WideColumn(int index) => BinaryPrimitives.ReadUInt16LittleEndian(_wide[(index * WideSize)..]);

    public MetricValue WideValue(int index) => new(BinaryPrimitives.ReadDoubleLittleEndian(_wide[((index * WideSize) + 2)..]));

    public static int HeaderSizeOf(byte tag) => tag == HistoryFormat.OldSampleTag ? OldHeaderSize : NewHeaderSize;

    /// <summary>The length of the whole record that starts with <paramref name="header"/>.</summary>
    public static int LengthOf(ReadOnlySpan<byte> header)
        => header[0] == HistoryFormat.OldSampleTag
            ? OldHeaderSize + (BinaryPrimitives.ReadUInt16LittleEndian(header[9..]) * NarrowSize)
            : NewHeaderSize + (BinaryPrimitives.ReadUInt16LittleEndian(header[14..]) * NarrowSize) +
                (BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) * WideSize);

    /// <summary>The most bytes a SAMPLE2 of <paramref name="pairs"/> pairs takes.</summary>
    public static int MaxLength(int pairs) => NewHeaderSize + (pairs * WideSize);

    /// <summary>
    /// Encodes a SAMPLE2 listing <paramref name="columns"/> with their <paramref name="values"/> into
    /// <paramref name="destination"/> and returns its length.
    /// </summary>
    public static int Write(Span<byte> destination, long time, uint elapsed, bool full, ReadOnlySpan<ushort> columns, KnownValues values)
    {
        int offset = NewHeaderSize;
        int narrow = 0;
        bool anyWide = false;
        foreach (ushort column in columns)
        {
            MetricValue value = values[column];
            if (value.IsWide)
            {
                anyWide = true;
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], column);
                BinaryPrimitives.WriteSingleLittleEndian(destination[(offset + 2)..], (float)value.Number);
                offset += NarrowSize;
                narrow++;
            }
        }

        // The wide part follows the narrow one; most samples have none.
        foreach (ushort column in anyWide ? columns : default)
        {
            MetricValue value = values[column];
            if (value.IsWide)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(destination[offset..], column);
                BinaryPrimitives.WriteDoubleLittleEndian(destination[(offset + 2)..], value.Number);
                offset += WideSize;
            }
        }

        destination[0] = HistoryFormat.SampleTag;
        destination[1] = full ? FullFlag : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(destination[2..], time);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[10..], elapsed);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[14..], (ushort)narrow);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[16..], (ushort)(columns.Length - narrow));
        return offset;
    }
}
