// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Storage;

/// <summary>
/// OS file-system implementation of <see cref="IStorageDevice"/> rooted at a directory,
/// backed by <see cref="RandomAccess"/> and <see cref="SafeFileHandle"/>.
/// </summary>
public sealed class FileSystemStorageDevice : IStorageDevice
{
    internal const string LockFileName = "db.lock";

    private static readonly Lock s_lockGate = new();
    private static readonly HashSet<string> s_activeLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _rootFullPath;
    private readonly bool _restrictFilePermissions;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemStorageDevice"/> class.
    /// </summary>
    /// <param name="rootDirectory">The directory path where database files are stored.</param>
    public FileSystemStorageDevice(string rootDirectory)
        : this(rootDirectory, restrictFilePermissions: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FileSystemStorageDevice"/> class.
    /// </summary>
    /// <param name="rootDirectory">The directory path where database files are stored.</param>
    /// <param name="restrictFilePermissions">
    /// Whether to restrict directory (<c>0700</c>) and newly opened writable file (<c>0600</c>) permissions to the current user on Unix platforms.
    /// </param>
    public FileSystemStorageDevice(string rootDirectory, bool restrictFilePermissions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        _rootFullPath = Path.GetFullPath(rootDirectory);
        _restrictFilePermissions = restrictFilePermissions;
        _ = Directory.CreateDirectory(_rootFullPath);

        if (_restrictFilePermissions && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                _rootFullPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <inheritdoc/>
    public bool FileExists(string relativePath) => File.Exists(this.ResolvePath(relativePath));

    /// <inheritdoc/>
    public IReadOnlyList<string> ListFiles()
    {
        if (!Directory.Exists(_rootFullPath))
        {
            return [];
        }

        string[] files = Directory.GetFiles(_rootFullPath, "*", SearchOption.TopDirectoryOnly);
        List<string> result = new(files.Length);
        for (int i = 0; i < files.Length; i++)
        {
            string fileName = Path.GetFileName(files[i]);
            if (!string.Equals(fileName, LockFileName, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(fileName);
            }
        }

        return result;
    }

    /// <inheritdoc/>
    public void DeleteFile(string relativePath)
    {
        string path = this.ResolvePath(relativePath);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <inheritdoc/>
    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
    {
        string source = this.ResolvePath(sourceRelativePath);
        string destination = this.ResolvePath(destinationRelativePath);
        File.Move(source, destination, overwrite);
    }

    /// <inheritdoc/>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "SafeFileHandle ownership is transferred to FileSystemStorageFile.")]
    public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
    {
        string path = this.ResolvePath(relativePath);
        FileMode mode = writable
            ? (truncate ? FileMode.Create : FileMode.OpenOrCreate)
            : FileMode.Open;
        FileAccess access = writable ? FileAccess.ReadWrite : FileAccess.Read;
        FileShare share = writable
            ? (FileShare.Read | FileShare.Delete)
            : (FileShare.ReadWrite | FileShare.Delete);

        SafeFileHandle handle = File.OpenHandle(path, mode, access, share, FileOptions.RandomAccess);
        if (writable && _restrictFilePermissions && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(handle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return new FileSystemStorageFile(handle);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "SafeFileHandle ownership is transferred to DirectoryLockHandle; disposed on exception.")]
    internal IDisposable AcquireExclusiveLock()
    {
        string lockPath = Path.Combine(_rootFullPath, LockFileName);
        lock (s_lockGate)
        {
            if (!s_activeLocks.Add(lockPath))
            {
                throw new IOException($"Database directory '{_rootFullPath}' is already open by another writer.");
            }
        }

        try
        {
            SafeFileHandle handle = File.OpenHandle(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                FileOptions.None);

            if (_restrictFilePermissions && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(handle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            return new DirectoryLockHandle(handle, lockPath);
        }
        catch (Exception ex)
        {
            lock (s_lockGate)
            {
                _ = s_activeLocks.Remove(lockPath);
            }

            throw new IOException($"Database directory '{_rootFullPath}' is already open by another process or cannot be locked.", ex);
        }
    }

    private sealed class DirectoryLockHandle(SafeFileHandle handle, string lockPath) : IDisposable
    {
        private readonly SafeFileHandle _handle = handle;
        private readonly string _lockPath = lockPath;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _handle.Dispose();
            }
            finally
            {
                lock (s_lockGate)
                {
                    _ = s_activeLocks.Remove(_lockPath);
                }
            }
        }
    }

    private string ResolvePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        string combined = Path.GetFullPath(Path.Combine(_rootFullPath, relativePath));
        string prefix = _rootFullPath.AsSpan().EndsWith(Path.DirectorySeparatorChar)
            ? _rootFullPath
            : _rootFullPath + Path.DirectorySeparatorChar;

        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!combined.StartsWith(prefix, comparison) || combined.Length <= prefix.Length)
        {
            throw new UnauthorizedAccessException("Storage path escapes the configured root directory.");
        }

        return combined;
    }

    private sealed class FileSystemStorageFile(SafeFileHandle handle) : IStorageFile
    {
        private readonly SafeFileHandle _handle = handle;

        public long Length => RandomAccess.GetLength(_handle);

        public int ReadAt(long offset, Span<byte> destination)
            => RandomAccess.Read(_handle, destination, offset);

        public void WriteAt(long offset, ReadOnlySpan<byte> source)
            => RandomAccess.Write(_handle, source, offset);

        public void SetLength(long length)
            => RandomAccess.SetLength(_handle, length);

        public void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                RandomAccess.FlushToDisk(_handle);
            }
        }

        public void Dispose() => _handle.Dispose();
    }
}
