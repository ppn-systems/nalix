// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>
/// A counter split into one cell per processor, each on its own cache line, so that threads do not contend on it.
/// </summary>
internal sealed class StripedCounter
{
    // 128 bytes per cell: a cache line plus the line the adjacent-line prefetcher pulls with it.
    private const int Stride = 16;

    private readonly int _mask;
    private readonly long[] _cells;

    public StripedCounter()
    {
        int stripes = (int)BitOperations.RoundUpToPowerOf2((uint)System.Environment.ProcessorCount);
        _mask = stripes - 1;

        // One unused stride in front keeps the first cell off the line of the array length.
        _cells = new long[(stripes + 1) * Stride];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Increment() => _ = Interlocked.Increment(ref _cells[((Thread.GetCurrentProcessorId() & _mask) + 1) * Stride]);

    public long Sum()
    {
        long sum = 0;
        for (int i = Stride; i < _cells.Length; i += Stride)
        {
            sum += Interlocked.Read(ref _cells[i]);
        }

        return sum;
    }
}
