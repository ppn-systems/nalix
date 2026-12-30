// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;

namespace Nalix.Database.Internal.Storage;

internal readonly struct MvccPagePin<TRow>(
    CowPageSlab<TRow> slab,
    ulong[] occupiedBits,
    int wordCount,
    int capacitySlots) : IDisposable
    where TRow : struct
{
    public readonly CowPageSlab<TRow> Slab = slab;
    public readonly ulong[] OccupiedBits = occupiedBits;
    public readonly int WordCount = wordCount;
    public readonly int CapacitySlots = capacitySlots;

    public void Dispose()
    {
        if (OccupiedBits is { Length: > 0 } bits)
        {
            ArrayPool<ulong>.Shared.Return(bits);
        }

        Slab?.Release();
    }
}
