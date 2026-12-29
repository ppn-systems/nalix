// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Storage;

/// <summary>
/// Provides a deterministic or cryptographic pseudo-random source for the database core.
/// </summary>
public interface IDatabaseRandom
{
    /// <summary>
    /// Returns the next unsigned 64-bit random integer.
    /// </summary>
    /// <returns>An unsigned 64-bit random value.</returns>
    ulong NextUInt64();

    /// <summary>
    /// Fills <paramref name="destination"/> with random bytes.
    /// </summary>
    /// <param name="destination">The span to fill.</param>
    void FillBytes(Span<byte> destination);
}
