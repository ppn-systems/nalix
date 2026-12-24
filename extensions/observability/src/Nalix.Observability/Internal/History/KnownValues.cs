// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Which value of each metric is known now, by slot, and the rules by which samples carry that from one time to
/// the next: a FULL sample lists everything known; any other lists what differs, unknown for what is lost; a
/// metric it does not list stays as it was (which is all an old SAMPLE can say).
/// </summary>
internal sealed class KnownValues
{
    private MetricValue[] _values;

    public KnownValues(int capacity)
    {
        _values = new MetricValue[capacity];
        this.Clear();
    }

    /// <summary>Gets or sets the value in <paramref name="slot"/>; setting beyond the end makes room.</summary>
    public MetricValue this[int slot]
    {
        get => _values[slot];
        set
        {
            // Checked here so the common case, one call per measured value, stays small enough to inline.
            if (slot >= _values.Length)
            {
                this.Reserve(slot + 1);
            }

            _values[slot] = value;
        }
    }

    public void Clear() => Array.Fill(_values, MetricValue.Unknown);

    /// <summary>Makes room for <paramref name="count"/> slots; new ones are unknown.</summary>
    public void Reserve(int count)
    {
        int length = _values.Length;
        if (count > length)
        {
            Array.Resize(ref _values, Math.Max(length * 2, count));
            Array.Fill(_values, MetricValue.Unknown, length, _values.Length - length);
        }
    }

    /// <summary>Gets all slots, for a reader that goes through them for every sample.</summary>
    public ReadOnlySpan<MetricValue> Values => _values;

    /// <summary>Reading: takes over what <paramref name="sample"/> says.</summary>
    /// <param name="sample">The next sample of the file.</param>
    /// <param name="slotOfColumn">The slot of each column of the file, negative for a column that is not wanted.</param>
    public void Apply(in SampleRecord sample, ReadOnlySpan<int> slotOfColumn)
    {
        if (sample.IsFull)
        {
            this.Clear();
        }

        // This runs for every pair on disk: locals keep the array and the counts out of the loops.
        MetricValue[] values = _values;
        int narrow = sample.NarrowCount;
        for (int i = 0; i < narrow; i++)
        {
            int column = sample.NarrowColumn(i);
            if (column < slotOfColumn.Length && slotOfColumn[column] >= 0)
            {
                values[slotOfColumn[column]] = sample.NarrowValue(i);
            }
        }

        int wide = sample.WideCount;
        for (int i = 0; i < wide; i++)
        {
            int column = sample.WideColumn(i);
            if (column < slotOfColumn.Length && slotOfColumn[column] >= 0)
            {
                values[slotOfColumn[column]] = sample.WideValue(i);
            }
        }
    }

    /// <summary>
    /// Writing: becomes the first <paramref name="count"/> slots of <paramref name="next"/> and collects in
    /// <paramref name="listed"/> the columns the sample saying so has to list.
    /// </summary>
    public void MoveTo(KnownValues next, int count, bool full, List<ushort> listed)
    {
        listed.Clear();
        this.Reserve(count);
        next.Reserve(count);
        Span<MetricValue> written = _values.AsSpan(0, count);
        ReadOnlySpan<MetricValue> measured = next._values.AsSpan(0, count);
        for (int column = 0; column < written.Length; column++)
        {
            MetricValue value = measured[column];

            // Compared by bits: what counts is whether the stored value differs.
            if (full ? value.IsKnown : BitConverter.DoubleToInt64Bits(value.Number) != BitConverter.DoubleToInt64Bits(written[column].Number))
            {
                listed.Add((ushort)column);
            }

            written[column] = value;
        }
    }
}
