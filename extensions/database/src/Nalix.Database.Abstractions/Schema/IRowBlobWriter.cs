// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Writes variable-length payloads into a blob arena and returns compact <see cref="BlobHandle"/> references.
/// </summary>
public interface IRowBlobWriter
{
    /// <summary>
    /// Writes raw binary bytes into the blob arena.
    /// </summary>
    /// <param name="source">The bytes to store.</param>
    /// <returns>A <see cref="BlobHandle"/> locating the stored payload, or <see cref="BlobHandle.Empty"/> when empty.</returns>
    BlobHandle WriteBlob(ReadOnlySpan<byte> source);

    /// <summary>
    /// Encodes and writes a UTF-8 string into the blob arena.
    /// </summary>
    /// <param name="value">The string to store, or <see langword="null"/>.</param>
    /// <returns>A <see cref="BlobHandle"/> locating the stored string, or <see cref="BlobHandle.Empty"/> when null or empty.</returns>
    BlobHandle WriteString(string? value);
}
