// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Database.Abstractions.Storage;

namespace Nalix.Database.Storage;

/// <summary>
/// Thread-safe in-memory <see cref="IStorageDevice"/> supporting Deterministic Simulation Testing (DST)
/// fault injection such as torn writes, bit flips, and flush failures.
/// </summary>
public sealed class InMemoryStorageDevice : IStorageDevice
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private int? _armedTornWritePersistBytes;
    private bool _armedFlushFailure;

    /// <summary>
    /// Arms a simulated torn write on the next <see cref="IStorageFile.WriteAt"/> call,
    /// persisting only <paramref name="persistByteCount"/> bytes and throwing <see cref="IOException"/>.
    /// </summary>
    /// <param name="persistByteCount">Number of leading bytes to persist before simulating power loss.</param>
    public void ArmTornWrite(int persistByteCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(persistByteCount);
        lock (_gate)
        {
            _armedTornWritePersistBytes = persistByteCount;
        }
    }

    /// <summary>
    /// Arms a simulated <see cref="IOException"/> on the next <see cref="IStorageFile.Flush"/> call.
    /// </summary>
    public void ArmFlushFailure()
    {
        lock (_gate)
        {
            _armedFlushFailure = true;
        }
    }

    /// <summary>
    /// Flips bits in an existing in-memory file at <paramref name="offset"/> to simulate silent disk corruption.
    /// </summary>
    /// <param name="relativePath">The target file path.</param>
    /// <param name="offset">The byte offset to corrupt.</param>
    /// <param name="xorMask">The XOR mask applied to the target byte.</param>
    public void CorruptFileByte(string relativePath, long offset, byte xorMask = 0xFF)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        lock (_gate)
        {
            if (!_files.TryGetValue(relativePath, out byte[]? data))
            {
                throw new FileNotFoundException("Target simulation file not found.", relativePath);
            }

            if ((ulong)offset >= (ulong)data.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            data[(int)offset] ^= xorMask;
        }
    }

    /// <inheritdoc/>
    public bool FileExists(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        lock (_gate)
        {
            return _files.ContainsKey(relativePath);
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> ListFiles()
    {
        lock (_gate)
        {
            string[] names = new string[_files.Count];
            int idx = 0;
            foreach (string key in _files.Keys)
            {
                names[idx++] = key;
            }

            return names;
        }
    }

    /// <inheritdoc/>
    public void DeleteFile(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        lock (_gate)
        {
            _ = _files.Remove(relativePath);
        }
    }

    /// <inheritdoc/>
    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRelativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRelativePath);

        lock (_gate)
        {
            if (!_files.TryGetValue(sourceRelativePath, out byte[]? data))
            {
                throw new FileNotFoundException("Source simulation file not found.", sourceRelativePath);
            }

            if (!overwrite && _files.ContainsKey(destinationRelativePath))
            {
                throw new IOException($"Destination file '{destinationRelativePath}' already exists.");
            }

            _files[destinationRelativePath] = data;
            _ = _files.Remove(sourceRelativePath);
        }
    }

    /// <inheritdoc/>
    public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        lock (_gate)
        {
            if (!_files.ContainsKey(relativePath))
            {
                if (!writable)
                {
                    throw new FileNotFoundException("Simulation file not found.", relativePath);
                }

                _files[relativePath] = [];
            }
            else if (writable && truncate)
            {
                _files[relativePath] = [];
            }

            return new InMemoryStorageFile(this, relativePath, writable);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            _files.Clear();
        }
    }

    private long GET_LENGTH(string path)
    {
        lock (_gate)
        {
            return _files.TryGetValue(path, out byte[]? data) ? data.Length : 0L;
        }
    }

    private int READ_AT(string path, long offset, Span<byte> destination)
    {
        lock (_gate)
        {
            if (!_files.TryGetValue(path, out byte[]? data) || offset >= data.Length)
            {
                return 0;
            }

            int available = data.Length - (int)offset;
            int toCopy = Math.Min(available, destination.Length);
            data.AsSpan((int)offset, toCopy).CopyTo(destination);
            return toCopy;
        }
    }

    private void WRITE_AT(string path, long offset, ReadOnlySpan<byte> source)
    {
        lock (_gate)
        {
            byte[] data = _files[path];
            int writeLen = source.Length;
            bool throwTorn = false;

            if (_armedTornWritePersistBytes is int persistBytes)
            {
                _armedTornWritePersistBytes = null;
                writeLen = Math.Min(writeLen, persistBytes);
                throwTorn = true;
            }

            int requiredEnd = checked((int)offset + writeLen);
            if (requiredEnd > data.Length)
            {
                Array.Resize(ref data, requiredEnd);
                _files[path] = data;
            }

            source[..writeLen].CopyTo(data.AsSpan((int)offset, writeLen));

            if (throwTorn)
            {
                throw new IOException("Simulated torn write power loss.");
            }
        }
    }

    private void SET_LENGTH(string path, long length)
    {
        lock (_gate)
        {
            byte[] data = _files[path];
            Array.Resize(ref data, checked((int)length));
            _files[path] = data;
        }
    }

    private void FLUSH()
    {
        lock (_gate)
        {
            if (_armedFlushFailure)
            {
                _armedFlushFailure = false;
                throw new IOException("Simulated disk flush failure.");
            }
        }
    }

    private sealed class InMemoryStorageFile(
        InMemoryStorageDevice owner,
        string path,
        bool writable) : IStorageFile
    {
        [SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed", Justification = "File handle does not own the parent InMemoryStorageDevice.")]
        private readonly InMemoryStorageDevice _owner = owner;
        private readonly string _path = path;
        private readonly bool _writable = writable;

        public long Length => _owner.GET_LENGTH(_path);

        public int ReadAt(long offset, Span<byte> destination) => _owner.READ_AT(_path, offset, destination);

        public void WriteAt(long offset, ReadOnlySpan<byte> source)
        {
            if (!_writable)
            {
                throw new NotSupportedException("File is opened read-only.");
            }

            _owner.WRITE_AT(_path, offset, source);
        }

        public void SetLength(long length)
        {
            if (!_writable)
            {
                throw new NotSupportedException("File is opened read-only.");
            }

            _owner.SET_LENGTH(_path, length);
        }

        public void Flush(bool flushToDisk) => _owner.FLUSH();

        public void Dispose()
        {
        }
    }
}
