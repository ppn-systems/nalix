// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Tests.TestSupport;

/// <summary>
/// Wraps an <see cref="IStorageDevice"/> and injects failures on demand: opening selected files
/// (<see cref="FailOpen"/>), moving files (<see cref="FailMoves"/>) or writing to any file (<see cref="FailWrites"/>).
/// </summary>
public sealed class FaultyStorageDevice(IStorageDevice inner) : IStorageDevice
{
    /// <summary>Gets or sets a predicate selecting relative paths whose open throws <see cref="UnauthorizedAccessException"/>.</summary>
    public Func<string, bool>? FailOpen { get; set; }

    /// <summary>Gets or sets a value indicating whether every <c>WriteAt</c> throws <see cref="IOException"/> and stores nothing.</summary>
    public bool FailWrites { get; set; }

    /// <summary>Gets or sets a value indicating whether every <c>MoveFile</c> throws <see cref="IOException"/> and moves nothing.</summary>
    public bool FailMoves { get; set; }

    /// <summary>Gets the number of reads from any file.</summary>
    public int ReadCount { get; private set; }

    /// <summary>Gets or sets a value indicating whether every <c>SetLength</c> throws <see cref="IOException"/>.</summary>
    public bool FailSetLength { get; set; }

    public bool FileExists(string relativePath) => inner.FileExists(relativePath);

    public IReadOnlyList<string> ListFiles() => inner.ListFiles();

    public void DeleteFile(string relativePath) => inner.DeleteFile(relativePath);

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
            : new FaultyStorageFile(this, inner.OpenFile(relativePath, writable, truncate));

    public void Dispose()
    {
    }

    private sealed class FaultyStorageFile(FaultyStorageDevice owner, IStorageFile file) : IStorageFile
    {
        public long Length => file.Length;

        public int ReadAt(long offset, Span<byte> destination)
        {
            owner.ReadCount++;
            return file.ReadAt(offset, destination);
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

        public void Flush(bool flushToDisk) => file.Flush(flushToDisk);

        public void Dispose() => file.Dispose();
    }
}
