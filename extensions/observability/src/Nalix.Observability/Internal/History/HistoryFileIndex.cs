// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The index of one day file: its blocks, its column records and the times of its first and last sample. It holds
/// positions, never values.
/// </summary>
/// <remarks>
/// <see cref="Refresh"/> keeps the index in step with the file: a file that has grown is read from
/// <see cref="End"/>, and the index is built anew when the file is shorter than that or is no longer the one it
/// was built from. The latter shows in the bytes just before <see cref="End"/>, or in a write that did not change
/// the length. The default value is the index of nothing.
/// </remarks>
/// <param name="Blocks">The blocks, in file order.</param>
/// <param name="Columns">The column records, in file order.</param>
/// <param name="First">The time of the first sample in the file, 0 without one.</param>
/// <param name="Last">The time of the last sample in the file, 0 without one.</param>
/// <param name="Samples">The number of samples.</param>
/// <param name="End">The end of the last complete record, 0 for a file that is no history file.</param>
/// <param name="Length">The length of the file when it was read.</param>
/// <param name="Written">The last write time of the file when it was read.</param>
/// <param name="Tail">The hash of the bytes just before <paramref name="End"/>.</param>
internal readonly record struct HistoryFileIndex(
    ImmutableArray<HistoryBlock> Blocks,
    ImmutableArray<HistoryFileIndex.Column> Columns,
    long First,
    long Last,
    int Samples,
    long End,
    long Length,
    DateTime Written,
    int Tail)
{
    /// <summary>One column record: the name a column id of the file stands for.</summary>
    public readonly record struct Column(ushort Id, string Name);

    /// <summary>The offset just past block number <paramref name="block"/>.</summary>
    public long EndOf(int block) => block + 1 < this.Blocks.Length ? this.Blocks[block + 1].Offset : this.End;

    /// <summary>The index of the file <paramref name="reader"/> has just opened, reusing what is still true of this one.</summary>
    /// <param name="reader">A reader that has not read a record yet; its position afterwards is undefined.</param>
    /// <param name="share">Returns the instance to keep of a name, so that equal names are held once.</param>
    public HistoryFileIndex Refresh(HistoryReader reader, Func<string, string> share)
    {
        long length = reader.Length;
        DateTime written = reader.Written;
        bool continued = this.End > 0 && length >= this.End && (length != this.Length || written == this.Written) &&
            reader.HashBefore(this.End) == this.Tail;
        if (continued && length == this.Length)
        {
            return this;
        }

        ImmutableArray<HistoryBlock>.Builder blocks = ImmutableArray.CreateBuilder<HistoryBlock>();
        ImmutableArray<Column>.Builder columns = ImmutableArray.CreateBuilder<Column>();
        long first = 0;
        long last = 0;
        int samples = 0;
        if (continued)
        {
            blocks.AddRange(this.Blocks);
            columns.AddRange(this.Columns);
            (first, last, samples) = (this.First, this.Last, this.Samples);
            reader.Seek(this.End);
        }

        while (reader.Next())
        {
            bool column = reader.Kind == HistoryFormat.ColumnTag;
            if (blocks.Count == 0 || (!column && reader.Sample.IsFull && blocks[^1].Samples > 0))
            {
                blocks.Add(HistoryBlock.At(reader.Offset, columns.Count));
            }

            if (column)
            {
                columns.Add(new Column(reader.Column.Id, share(reader.Column.Name)));
                continue;
            }

            long time = reader.Sample.Time;
            blocks[^1] = blocks[^1].With(time);
            first = samples == 0 ? time : first;
            last = time;
            samples++;
        }

        long end = reader.IsValid ? reader.Position : 0;
        return new HistoryFileIndex(
            blocks.ToImmutable(), columns.ToImmutable(), first, last, samples, end, length, written, reader.HashBefore(end));
    }
}
