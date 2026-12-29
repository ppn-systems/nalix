// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Security.Cryptography;
using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Storage;

/// <summary>
/// Cryptographic random source implementation of <see cref="IDatabaseRandom"/>.
/// </summary>
public sealed class SystemDatabaseRandom : IDatabaseRandom
{
    /// <summary>
    /// Gets the shared singleton instance of <see cref="SystemDatabaseRandom"/>.
    /// </summary>
    public static SystemDatabaseRandom Instance { get; } = new();

    private SystemDatabaseRandom()
    {
    }

    /// <inheritdoc/>
    public ulong NextUInt64()
    {
        Span<byte> buffer = stackalloc byte[8];
        RandomNumberGenerator.Fill(buffer);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(buffer);
    }

    /// <inheritdoc/>
    public void FillBytes(Span<byte> destination) => RandomNumberGenerator.Fill(destination);
}
