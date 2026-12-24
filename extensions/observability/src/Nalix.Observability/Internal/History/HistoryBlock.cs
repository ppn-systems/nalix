// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Where one block of a day file lies and which times it holds. A block is what lies between one FULL sample and
/// the next; the first block of a file starts at its first record, whatever that is. Reading can therefore start
/// at any block with nothing known.
/// </summary>
/// <param name="Offset">The byte offset of the first record of the block.</param>
/// <param name="Columns">
/// The number of column records of the file before <paramref name="Offset"/>. A reader that starts here maps just
/// these: writers before id allocation by the highest id could, after a sample that failed, give an id already in
/// the file to another name, which holds only from there on.
/// </param>
/// <param name="MinTime">The smallest sample time; the wall clock can go back, so not always the first one.</param>
/// <param name="MaxTime">The largest sample time.</param>
/// <param name="Samples">The number of samples.</param>
internal readonly record struct HistoryBlock(long Offset, int Columns, long MinTime, long MaxTime, int Samples)
{
    /// <summary>A block starting at <paramref name="offset"/> that holds no sample yet.</summary>
    public static HistoryBlock At(long offset, int columns) => new(offset, columns, long.MaxValue, long.MinValue, 0);

    /// <summary>The block with one more sample.</summary>
    public HistoryBlock With(long time)
        => this with { MinTime = Math.Min(this.MinTime, time), MaxTime = Math.Max(this.MaxTime, time), Samples = this.Samples + 1 };

    /// <summary>Whether the block can hold a sample in [<paramref name="from"/>, <paramref name="to"/>].</summary>
    public bool Overlaps(long from, long to) => this.Samples > 0 && this.MinTime <= to && this.MaxTime >= from;
}
