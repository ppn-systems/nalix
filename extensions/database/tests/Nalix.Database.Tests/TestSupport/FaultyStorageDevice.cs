// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Tests.TestSupport;

/// <summary>
/// Wraps an <see cref="IStorageDevice"/> and injects failures on demand: opening selected files
/// (<see cref="FailOpen"/>), reading selected files (<see cref="FailReads"/>), moving files (<see cref="FailMoves"/>) or writing
/// to any file (<see cref="FailWrites"/>).
/// </summary>
public sealed class FaultyStorageDevice(IStorageDevice inner) : IStorageDevice
{
    /// <summary>Gets or sets a predicate selecting relative paths whose open throws <see cref="UnauthorizedAccessException"/>.</summary>
    public Func<string, bool>? FailOpen { get; set; }

    /// <summary>Gets or sets a predicate selecting relative paths whose reads throw <see cref="IOException"/>.</summary>
    public Func<string, bool>? FailReads { get; set; }

    /// <summary>Gets or sets a value indicating whether every flush to disk throws <see cref="IOException"/>.</summary>
    public bool FailFlush { get; set; }

    /// <summary>Gets or sets a value indicating whether every <c>WriteAt</c> throws <see cref="IOException"/> and stores nothing.</summary>
    public bool FailWrites { get; set; }

    /// <summary>Gets or sets a value indicating whether every <c>MoveFile</c> throws <see cref="IOException"/> and moves nothing.</summary>
    public bool FailMoves { get; set; }

    /// <summary>Gets the number of reads from any file.</summary>
    public int ReadCount { get; private set; }

    /// <summary>Gets or sets a value indicating whether every <c>SetLength</c> throws <see cref="IOException"/>.</summary>
    public bool FailSetLength { get; set; }

    /// <summary>Gets or sets a value indicating whether every file deletion throws <see cref="IOException"/>.</summary>
    public bool FailDelete { get; set; }

    public bool FileExists(string relativePath) => inner.FileExists(relativePath);

    public IReadOnlyList<string> ListFiles() => inner.ListFiles();

    public void DeleteFile(string relativePath)
    {
        if (this.FailDelete)
        {
            throw new IOException("Simulated delete failure.");
        }

        inner.DeleteFile(relativePath);
    }

    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
    {
        if (this.FailMoves)
        {
            throw new IOException("Simulated move failure.");
        }

        inner.MoveFile(sourceRelativePath, destinationRelativePath, overwrite);
    }

    public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
        => this.FailOpen?.Invoke(relativePath) == true
            ? throw new UnauthorizedAccessException("Simulated access denied.")
            : new FaultyStorageFile(this, relativePath, inner.OpenFile(relativePath, writable, truncate));

    public void Dispose()
    {
    }

    private sealed class FaultyStorageFile(FaultyStorageDevice owner, string path, IStorageFile file) : IStorageFile
    {
        public long Length => file.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            owner.ReadCount++;
            return owner.FailReads?.Invoke(path) == true
                ? throw new IOException("Simulated read failure.")
                : file.ReadAt(offset, destination);
        }

        public void WriteAt(long offset, ReadOnlySpan<byte> source)
        {
            if (owner.FailWrites)
            {
                throw new IOException("Simulated write failure (disk full).");
            }

            file.WriteAt(offset, source);
        }

        public void SetLength(long length)
        {
            if (owner.FailSetLength)
            {
                throw new IOException("Simulated set-length failure.");
            }

            file.SetLength(length);
        }

        public void Flush(bool flushToDisk)
        {
            if (owner.FailFlush && flushToDisk)
            {
                throw new IOException("Simulated flush failure.");
            }

            file.Flush(flushToDisk);
        }

        public void Dispose() => file.Dispose();
    }
}
