// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Storage;

/// <summary>
/// Deterministic XorShift64* pseudo-random generator for reproducible simulation testing.
/// </summary>
public sealed class DeterministicRandom : IDatabaseRandom
{
    private ulong _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeterministicRandom"/> class.
    /// </summary>
    /// <param name="seed">The non-zero seed value (0 is mapped to a fixed non-zero constant).</param>
    public DeterministicRandom(ulong seed = 0x9E3779B97F4A7C15UL) => _state = seed == 0UL ? 0x9E3779B97F4A7C15UL : seed;

    /// <inheritdoc/>
    public ulong NextUInt64()
    {
        ulong x = _state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _state = x;
        return x * 0x2545F4914F6CDD1DUL;
    }

    /// <inheritdoc/>
    public void FillBytes(Span<byte> destination)
    {
        int offset = 0;
        while (offset + 8 <= destination.Length)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(offset, 8), this.NextUInt64());
            offset += 8;
        }

        if (offset < destination.Length)
        {
            Span<byte> tail = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(tail, this.NextUInt64());
            tail[..(destination.Length - offset)].CopyTo(destination[offset..]);
        }
    }
}
