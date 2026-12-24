// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Environment.Diagnostics;

/// <summary>
/// A counter for hot paths, read by reports: one cell per processor, so threads on different cores do not take the
/// same cache line for writing on every count. <see cref="Sum"/> walks all cells.
/// </summary>
/// <remarks>
/// A thread can move to another processor between reading its id and writing, so a cell can have more than one
/// writer and is still changed with <see cref="Interlocked"/>. While only <see cref="Add"/> and
/// <see cref="Increment"/> run, with values that are not negative, no cell ever falls, so sums read one after the
/// other never go down.
/// <para>
/// One instance holds 128 bytes for every processor, the processor count rounded up to a power of two, and 128 bytes
/// of padding, besides the object and array headers: 640 bytes on 4 processors, about 8 KB on 64.
/// </para>
/// </remarks>
public sealed class ShardedCounter
{
    /// <summary>Longs between two cells: 128 bytes, two 64-byte lines, which also covers adjacent-line prefetch.</summary>
    private const int Stride = 16;

    private readonly long[] _cells;
    private readonly int _mask;

    /// <summary>
    /// Creates a counter at zero and allocates its cells. Meant to be kept for as long as the thing it counts,
    /// not to be created per message or connection.
    /// </summary>
    public ShardedCounter()
    {
        int count = (int)BitOperations.RoundUpToPowerOf2((uint)System.Environment.ProcessorCount);
        _mask = count - 1;

        // One stride of padding in front keeps the first cell off the line that holds the array length.
        _cells = new long[(count + 1) * Stride];
    }

    /// <summary>Adds <paramref name="value"/> to the cell of the current processor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(long value)
        => _ = Interlocked.Add(ref _cells[((Thread.GetCurrentProcessorId() & _mask) + 1) * Stride], value);

    /// <summary>Adds one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Increment() => this.Add(1);

    /// <summary>Returns the sum of all cells.</summary>
    public long Sum()
    {
        long sum = 0;
        for (int i = Stride; i < _cells.Length; i += Stride)
        {
            sum += Volatile.Read(ref _cells[i]);
        }

        return sum;
    }

    /// <summary>Sets every cell to zero. Counts made while this runs may survive it.</summary>
    public void Reset()
    {
        for (int i = Stride; i < _cells.Length; i += Stride)
        {
            _ = Interlocked.Exchange(ref _cells[i], 0);
        }
    }
}
