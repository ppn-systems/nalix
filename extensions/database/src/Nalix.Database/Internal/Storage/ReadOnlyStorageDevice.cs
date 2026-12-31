// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Decorates an <see cref="IStorageDevice"/> so that nothing can be written, truncated, renamed or deleted through it.
/// A rescue open uses it as a hard guarantee that a damaged store is never modified.
/// </summary>
internal sealed class ReadOnlyStorageDevice : IStorageDevice
{
    private readonly IStorageDevice _inner;
    private readonly bool _ownsInner;

    public ReadOnlyStorageDevice(IStorageDevice inner, bool ownsInner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _ownsInner = ownsInner;
    }

    public bool FileExists(string relativePath) => _inner.FileExists(relativePath);

    public IReadOnlyList<string> ListFiles() => _inner.ListFiles();

    public void DeleteFile(string relativePath) => throw CreateReadOnlyException();

    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite) => throw CreateReadOnlyException();

    public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
    {
        if (writable || truncate)
        {
            throw CreateReadOnlyException();
        }

        return new ReadOnlyFile(_inner.OpenFile(relativePath, writable: false));
    }

    public void Dispose()
    {
        if (_ownsInner)
        {
            _inner.Dispose();
        }
    }

    private static NotSupportedException CreateReadOnlyException()
        => new("The storage device was opened read-only for a rescue open and cannot be modified.");

    private sealed class ReadOnlyFile(IStorageFile inner) : IStorageFile
    {
        private readonly IStorageFile _inner = inner;

        public long Length => _inner.Length;

        public int ReadAt(long offset, Span<byte> destination) => _inner.ReadAt(offset, destination);

        public void WriteAt(long offset, ReadOnlySpan<byte> source) => throw CreateReadOnlyException();

        public void SetLength(long length) => throw CreateReadOnlyException();

        public void Flush(bool flushToDisk)
        {
        }

        public void Dispose() => _inner.Dispose();
    }
}