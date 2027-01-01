// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;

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
    private readonly Action<string> _syncDirectory;
    private volatile bool _hasUnsyncedMove;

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
        : this(rootDirectory, restrictFilePermissions, DirectorySync.Flush)
    {
    }

    /// <summary>Initializes a device that makes changed file names durable through <paramref name="syncDirectory"/>.</summary>
    internal FileSystemStorageDevice(string rootDirectory, bool restrictFilePermissions, Action<string> syncDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        _rootFullPath = Path.GetFullPath(rootDirectory);
        _restrictFilePermissions = restrictFilePermissions;
        _syncDirectory = syncDirectory;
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
            if (_hasUnsyncedMove)
            {
                // The file that replaces this one may not have its name on the disk yet.
                this.SyncMoves();
            }

            File.Delete(path);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The new name is also made durable. If that fails, the file is still moved and this does not throw, but
    /// <see cref="DeleteFile"/> tries it again and deletes nothing until it succeeds.
    /// </remarks>
    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
    {
        string source = this.ResolvePath(sourceRelativePath);
        string destination = this.ResolvePath(destinationRelativePath);
        File.Move(source, destination, overwrite);
        _hasUnsyncedMove = true;
        try
        {
            this.SyncMoves();
        }
        catch (IOException)
        {
        }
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

        bool isNew = writable && !File.Exists(path);
        SafeFileHandle handle = File.OpenHandle(path, mode, access, share, FileOptions.RandomAccess);
        if (writable && _restrictFilePermissions && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(handle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return new FileSystemStorageFile(handle, isNew ? () => _syncDirectory(_rootFullPath) : null);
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

    private void SyncMoves()
    {
        _syncDirectory(_rootFullPath);
        _hasUnsyncedMove = false;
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

    /// <param name="handle">The open file, owned by this instance.</param>
    /// <param name="syncName">Makes the name of a file that was just created durable, or <see langword="null"/> when it already is.</param>
    private sealed class FileSystemStorageFile(SafeFileHandle handle, Action? syncName) : IStorageFile
    {
        private readonly SafeFileHandle _handle = handle;
        private Action? _syncName = syncName;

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
                if (_syncName is not null)
                {
                    _syncName();
                    _syncName = null;
                }
            }
        }

        public void Dispose() => _handle.Dispose();
    }
}
