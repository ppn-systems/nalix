// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;

namespace Nalix.Database.Internal.Storage;

internal struct MvccPagePin<TRow>(
    CowPageSlab<TRow> slab,
    ulong[] occupiedBits,
    int wordCount,
    int capacitySlots)
    where TRow : struct
{
    private CowPageSlab<TRow>? _slab = slab;
    private ulong[]? _occupiedBits = occupiedBits;

    public readonly CowPageSlab<TRow>? Slab => _slab;

    public readonly ulong[]? OccupiedBits => _occupiedBits;

    public readonly int WordCount { get; } = wordCount;

    public readonly int CapacitySlots { get; } = capacitySlots;

    public void Release()
    {
        ulong[]? bits = Interlocked.Exchange(ref _occupiedBits, null);
        if (bits is { Length: > 0 })
        {
            ArrayPool<ulong>.Shared.Return(bits);
        }

        CowPageSlab<TRow>? slab = Interlocked.Exchange(ref _slab, null);
        slab?.Release();
    }
}
