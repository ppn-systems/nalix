// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Reads variable-length payloads referenced by <see cref="BlobHandle"/> values inside a row slot.
/// </summary>
public interface IRowBlobReader
{
    /// <summary>
    /// Reads raw binary payload bytes for the specified <paramref name="handle"/>.
    /// </summary>
    /// <param name="handle">The blob handle stored in the fixed row slot.</param>
    /// <returns>A read-only span over the payload bytes, or an empty span when <see cref="BlobHandle.IsEmpty"/> is <see langword="true"/>.</returns>
    ReadOnlySpan<byte> ReadBlob(BlobHandle handle);

    /// <summary>
    /// Decodes a UTF-8 string for the specified <paramref name="handle"/>.
    /// </summary>
    /// <param name="handle">The blob handle stored in the fixed row slot.</param>
    /// <returns>The decoded string, or <see cref="string.Empty"/> when <see cref="BlobHandle.IsEmpty"/> is <see langword="true"/>.</returns>
    string ReadString(BlobHandle handle);
}
