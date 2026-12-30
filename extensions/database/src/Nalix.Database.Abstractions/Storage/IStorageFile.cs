// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Storage;

/// <summary>
/// Represents a random-access persistent file handle abstracted for Deterministic Simulation Testing (DST).
/// </summary>
public interface IStorageFile : IDisposable
{
    /// <summary>
    /// Gets the current length of the file in bytes.
    /// </summary>
    long Length { get; }

    /// <summary>
    /// Reads up to <paramref name="destination"/> bytes starting at <paramref name="offset"/>.
    /// </summary>
    /// <param name="offset">The byte offset in the file.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The number of bytes actually read.</returns>
    int ReadAt(long offset, Span<byte> destination);

    /// <summary>
    /// Writes <paramref name="source"/> bytes starting at <paramref name="offset"/>.
    /// </summary>
    /// <param name="offset">The byte offset in the file.</param>
    /// <param name="source">The source bytes to write.</param>
    void WriteAt(long offset, ReadOnlySpan<byte> source);

    /// <summary>
    /// Truncates or extends the file to <paramref name="length"/> bytes.
    /// </summary>
    /// <param name="length">The new length in bytes.</param>
    void SetLength(long length);

    /// <summary>
    /// Flushes buffered writes, optionally forcing durable media synchronization (<c>fsync</c>).
    /// </summary>
    /// <param name="flushToDisk">Whether to force durable physical media synchronization.</param>
    void Flush(bool flushToDisk);
}
