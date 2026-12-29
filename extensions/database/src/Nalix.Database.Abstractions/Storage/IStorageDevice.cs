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

/// <summary>
/// Abstracts directory-scoped file operations so WAL and snapshot code can run against either
/// real OS files or a deterministic in-memory fault-injecting simulator.
/// </summary>
public interface IStorageDevice : IDisposable
{
    /// <summary>
    /// Determines whether a file at <paramref name="relativePath"/> exists.
    /// </summary>
    /// <param name="relativePath">The relative file path within this storage root.</param>
    /// <returns><see langword="true"/> if the file exists; otherwise, <see langword="false"/>.</returns>
    bool FileExists(string relativePath);

    /// <summary>
    /// Lists all relative file paths currently present under this storage root.
    /// </summary>
    /// <returns>A read-only list of relative file paths.</returns>
    IReadOnlyList<string> ListFiles();

    /// <summary>
    /// Deletes the file at <paramref name="relativePath"/> if it exists.
    /// </summary>
    /// <param name="relativePath">The relative file path.</param>
    void DeleteFile(string relativePath);

    /// <summary>
    /// Moves or atomically renames a file from <paramref name="sourceRelativePath"/> to <paramref name="destinationRelativePath"/>.
    /// </summary>
    /// <param name="sourceRelativePath">The source relative path.</param>
    /// <param name="destinationRelativePath">The destination relative path.</param>
    /// <param name="overwrite">Whether to overwrite an existing destination file.</param>
    void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite);

    /// <summary>
    /// Opens or creates a file at <paramref name="relativePath"/>.
    /// </summary>
    /// <param name="relativePath">The relative file path.</param>
    /// <param name="writable">Whether write access is required.</param>
    /// <param name="truncate">Whether an existing file should be truncated to zero bytes on open.</param>
    /// <returns>An open <see cref="IStorageFile"/> handle.</returns>
    IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false);
}
