// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Tests.TestSupport;

/// <summary>
/// Wraps an <see cref="IStorageDevice"/> and injects failures on demand: opening selected files
/// (<see cref="FailOpen"/>), reading selected files (<see cref="FailReads"/>), writing to any file (<see cref="FailWrites"/>),
/// a full disk (<see cref="FreeBytes"/>), and flushing, deleting or moving files.
/// </summary>
public sealed class FaultyStorageDevice(IStorageDevice inner) : IStorageDevice
{
    /// <summary>Gets or sets a predicate selecting relative paths whose open throws <see cref="UnauthorizedAccessException"/>.</summary>
    public Func<string, bool>? FailOpen { get; set; }

    /// <summary>Gets or sets a predicate selecting relative paths whose reads throw <see cref="IOException"/>.</summary>
    public Func<string, bool>? FailReads { get; set; }

    /// <summary>Gets or sets a value indicating whether every <c>WriteAt</c> throws <see cref="IOException"/> and stores nothing.</summary>
    public bool FailWrites { get; set; }

    /// <summary>Gets or sets a value indicating whether every <c>MoveFile</c> throws <see cref="IOException"/> and moves nothing.</summary>
    public bool FailMoves { get; set; }

    /// <summary>Gets the number of reads from any file.</summary>
    public int ReadCount { get; private set; }

    /// <summary>Gets the number of files that are open.</summary>
    public int OpenFileCount { get; private set; }

    /// <summary>Gets or sets a value indicating whether every <c>SetLength</c> throws <see cref="IOException"/>.</summary>
    public bool FailSetLength { get; set; }

    /// <summary>Gets or sets a value indicating whether every flush to the disk throws <see cref="IOException"/>.</summary>
    public bool FailFlushes { get; set; }

    /// <summary>
    /// Gets or sets how many bytes files may still grow, or <see langword="null"/> for a disk that is never full. A write
    /// that does not fit stores what fits and throws <see cref="IOException"/>.
    /// </summary>
    public long? FreeBytes { get; set; }

    /// <summary>Gets or sets a predicate selecting relative paths whose writes store half of the data and throw <see cref="IOException"/>.</summary>
    public Func<string, bool>? TearWrites { get; set; }

    /// <summary>Gets or sets a value indicating whether deleting a file throws <see cref="IOException"/>.</summary>
    public bool FailDeletes { get; set; }

    /// <summary>Gets or sets which files another program holds: they can be read, but not written, replaced or deleted.</summary>
    public Func<string, bool>? HeldFiles { get; set; }

    /// <summary>Gets or sets how many files may still be moved before a move throws, or <see langword="null"/> for no limit.</summary>
    public int? RemainingMoves { get; set; }

    public bool FileExists(string relativePath) => inner.FileExists(relativePath);

    public IReadOnlyList<string> ListFiles() => inner.ListFiles();

    public void DeleteFile(string relativePath)
    {
        if (this.FailDeletes)
        {
            throw new IOException("Simulated delete failure.");
        }

        this.ThrowIfHeld(relativePath);

        inner.DeleteFile(relativePath);
    }

    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
    {
        if (this.FailMoves)
        {
            throw new IOException("Simulated move failure.");
        }

        this.ThrowIfHeld(sourceRelativePath);
        this.ThrowIfHeld(destinationRelativePath);
        if (this.RemainingMoves is int moves && --moves < 0)
        {
            throw new IOException("Simulated power cut before a move.");
        }

        this.RemainingMoves--;
        inner.MoveFile(sourceRelativePath, destinationRelativePath, overwrite);
    }

    public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
    {
        if (writable)
        {
            this.ThrowIfHeld(relativePath);
        }

        if (this.FailOpen?.Invoke(relativePath) == true)
        {
            throw new UnauthorizedAccessException("Simulated access denied.");
        }

        FaultyStorageFile file = new(this, relativePath, inner.OpenFile(relativePath, writable, truncate));
        this.OpenFileCount++;
        return file;
    }

    private void ThrowIfHeld(string path)
    {
        if (this.HeldFiles?.Invoke(path) == true && inner.FileExists(path))
        {
            throw new IOException($"The process cannot access the file '{path}' because it is being used by another process.");
        }
    }

    public void Dispose()
    {
    }

    private sealed class FaultyStorageFile(FaultyStorageDevice owner, string path, IStorageFile file) : IStorageFile
    {
        private bool _disposed;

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

            if (owner.TearWrites?.Invoke(path) == true)
            {
                file.WriteAt(offset, source[..(source.Length / 2)]);
                throw new IOException("Simulated torn write.");
            }

            long growth = Math.Max(0L, offset + source.Length - file.Length);
            if (owner.FreeBytes is long free && growth > free)
            {
                owner.FreeBytes = 0L;
                file.WriteAt(offset, source[..(int)(source.Length - growth + free)]);
                throw new IOException("There is not enough space on the disk.");
            }

            owner.FreeBytes -= growth;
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
            if (flushToDisk && owner.FailFlushes)
            {
                throw new IOException("Simulated flush failure.");
            }

            file.Flush(flushToDisk);
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner.OpenFileCount--;
            }

            file.Dispose();
        }
    }
}
