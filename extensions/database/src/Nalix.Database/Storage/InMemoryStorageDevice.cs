// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Storage;

/// <summary>
/// Thread-safe in-memory <see cref="IStorageDevice"/> backed by pooled 64 KiB chunks (<see cref="BufferLease.ByteArrayPool"/>),
/// supporting Deterministic Simulation Testing (DST) fault injection such as torn writes, bit flips, and flush failures.
/// </summary>
public sealed class InMemoryStorageDevice : IStorageDevice
{
    private const int ChunkSize = 65536;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SimulatedFileBuffer> _files = new(StringComparer.Ordinal);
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
            if (!_files.TryGetValue(relativePath, out SimulatedFileBuffer? buffer))
            {
                throw new FileNotFoundException("Target simulation file not found.", relativePath);
            }

            if ((ulong)offset >= (ulong)buffer.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            buffer.CorruptByte(offset, xorMask);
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
            if (_files.Remove(relativePath, out SimulatedFileBuffer? removed))
            {
                removed.MarkDeleted();
                removed.Dispose();
            }
        }
    }

    /// <inheritdoc/>
    public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRelativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationRelativePath);

        lock (_gate)
        {
            if (!_files.TryGetValue(sourceRelativePath, out SimulatedFileBuffer? buffer))
            {
                throw new FileNotFoundException("Source simulation file not found.", sourceRelativePath);
            }

            if (_files.TryGetValue(destinationRelativePath, out SimulatedFileBuffer? existingDest))
            {
                if (!overwrite)
                {
                    throw new IOException($"Destination file '{destinationRelativePath}' already exists.");
                }

                existingDest.MarkDeleted();
                existingDest.Dispose();
            }

            _files[destinationRelativePath] = buffer;
            _ = _files.Remove(sourceRelativePath);
        }
    }

    /// <inheritdoc/>
    public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        lock (_gate)
        {
            if (!_files.TryGetValue(relativePath, out SimulatedFileBuffer? buffer))
            {
                if (!writable)
                {
                    throw new FileNotFoundException("Simulation file not found.", relativePath);
                }

                buffer = new SimulatedFileBuffer();
                _files[relativePath] = buffer;
            }
            else if (writable && truncate)
            {
                buffer.SetLength(0L);
            }

            return new InMemoryStorageFile(this, buffer, writable);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            foreach (SimulatedFileBuffer buffer in _files.Values)
            {
                buffer.MarkDeleted();
                buffer.Dispose();
            }

            _files.Clear();
        }
    }

    private int ReadAt(SimulatedFileBuffer buffer, long offset, Span<byte> destination)
    {
        lock (_gate)
        {
            return buffer.IsDeleted ? 0 : buffer.ReadAt(offset, destination);
        }
    }

    private void WriteAt(SimulatedFileBuffer buffer, long offset, ReadOnlySpan<byte> source)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(buffer.IsDeleted, nameof(InMemoryStorageDevice));

            int writeLen = source.Length;
            bool throwTorn = false;

            if (_armedTornWritePersistBytes is int persistBytes)
            {
                _armedTornWritePersistBytes = null;
                writeLen = Math.Min(writeLen, persistBytes);
                throwTorn = true;
            }

            buffer.WriteAt(offset, source[..writeLen]);

            if (throwTorn)
            {
                throw new IOException("Simulated torn write power loss.");
            }
        }
    }

    private void SetLength(SimulatedFileBuffer buffer, long length)
    {
        lock (_gate)
        {
            if (!buffer.IsDeleted)
            {
                buffer.SetLength(length);
            }
        }
    }

    private void Flush()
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

    private sealed class SimulatedFileBuffer : IDisposable
    {
        private readonly List<byte[]> _chunks = [];
        private long _length;
        private bool _deleted;

        public long Length => _length;

        public bool IsDeleted => _deleted;

        public void MarkDeleted() => _deleted = true;

        public int ReadAt(long offset, Span<byte> destination)
        {
            if (offset < 0 || offset >= _length || destination.IsEmpty)
            {
                return 0;
            }

            int available = (int)Math.Min(destination.Length, _length - offset);
            int remaining = available;
            long cursor = offset;
            int destOffset = 0;

            while (remaining > 0)
            {
                int chunkIdx = (int)(cursor / ChunkSize);
                int chunkOffset = (int)(cursor % ChunkSize);
                int copyLen = Math.Min(remaining, ChunkSize - chunkOffset);

                _chunks[chunkIdx].AsSpan(chunkOffset, copyLen).CopyTo(destination.Slice(destOffset, copyLen));

                cursor += copyLen;
                destOffset += copyLen;
                remaining -= copyLen;
            }

            return available;
        }

        public void WriteAt(long offset, ReadOnlySpan<byte> source)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            if (source.IsEmpty)
            {
                return;
            }

            long requiredEnd = offset + source.Length;
            int neededChunks = (int)((requiredEnd + ChunkSize - 1) / ChunkSize);
            while (_chunks.Count < neededChunks)
            {
                byte[] rented = BufferLease.ByteArrayPool.Rent(ChunkSize);
                _chunks.Add(rented);
            }

            if (offset > _length)
            {
                this.ZeroRange(_length, offset - _length);
            }

            long cursor = offset;
            int srcOffset = 0;
            int remaining = source.Length;

            while (remaining > 0)
            {
                int chunkIdx = (int)(cursor / ChunkSize);
                int chunkOffset = (int)(cursor % ChunkSize);
                int copyLen = Math.Min(remaining, ChunkSize - chunkOffset);

                source.Slice(srcOffset, copyLen).CopyTo(_chunks[chunkIdx].AsSpan(chunkOffset, copyLen));

                cursor += copyLen;
                srcOffset += copyLen;
                remaining -= copyLen;
            }

            if (requiredEnd > _length)
            {
                _length = requiredEnd;
            }
        }

        public void SetLength(long length)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);

            int neededChunks = length == 0 ? 0 : (int)((length + ChunkSize - 1) / ChunkSize);
            while (_chunks.Count > neededChunks)
            {
                int last = _chunks.Count - 1;
                BufferLease.ByteArrayPool.Return(_chunks[last]);
                _chunks.RemoveAt(last);
            }

            while (_chunks.Count < neededChunks)
            {
                byte[] rented = BufferLease.ByteArrayPool.Rent(ChunkSize);
                rented.AsSpan(0, ChunkSize).Clear();
                _chunks.Add(rented);
            }

            if (length > _length && _chunks.Count > 0)
            {
                int tailStart = (int)(_length % ChunkSize);
                if (tailStart != 0 && _length / ChunkSize < _chunks.Count)
                {
                    _chunks[(int)(_length / ChunkSize)].AsSpan(tailStart, ChunkSize - tailStart).Clear();
                }
            }

            _length = length;
        }

        private void ZeroRange(long startOffset, long length)
        {
            long cursor = startOffset;
            long remaining = length;
            while (remaining > 0)
            {
                int chunkIdx = (int)(cursor / ChunkSize);
                int chunkOffset = (int)(cursor % ChunkSize);
                int clearLen = (int)Math.Min(remaining, ChunkSize - chunkOffset);
                _chunks[chunkIdx].AsSpan(chunkOffset, clearLen).Clear();
                cursor += clearLen;
                remaining -= clearLen;
            }
        }

        public void CorruptByte(long offset, byte xorMask)
        {
            int chunkIdx = (int)(offset / ChunkSize);
            int chunkOffset = (int)(offset % ChunkSize);
            _chunks[chunkIdx][chunkOffset] ^= xorMask;
        }

        public void Dispose()
        {
            for (int i = 0; i < _chunks.Count; i++)
            {
                BufferLease.ByteArrayPool.Return(_chunks[i]);
            }

            _chunks.Clear();
            _length = 0L;
        }
    }

    private sealed class InMemoryStorageFile(
        InMemoryStorageDevice owner,
        SimulatedFileBuffer buffer,
        bool writable) : IStorageFile
    {
        [SuppressMessage(
            "Reliability",
            "CA2213:Disposable fields should be disposed",
            Justification = "File handle does not own the parent InMemoryStorageDevice.")]
        private readonly InMemoryStorageDevice _owner = owner;
        [SuppressMessage(
            "Reliability",
            "CA2213:Disposable fields should be disposed",
            Justification = "File handle does not own the parent SimulatedFileBuffer.")]
        private readonly SimulatedFileBuffer _buffer = buffer;
        private readonly bool _writable = writable;

        public long Length
        {
            get
            {
                lock (_owner._gate)
                {
                    return _buffer.IsDeleted ? 0L : _buffer.Length;
                }
            }
        }

        public int ReadAt(long offset, Span<byte> destination) => _owner.ReadAt(_buffer, offset, destination);

        public void WriteAt(long offset, ReadOnlySpan<byte> source)
        {
            if (!_writable)
            {
                throw new NotSupportedException("File is opened read-only.");
            }

            _owner.WriteAt(_buffer, offset, source);
        }

        public void SetLength(long length)
        {
            if (!_writable)
            {
                throw new NotSupportedException("File is opened read-only.");
            }

            _owner.SetLength(_buffer, length);
        }

        public void Flush(bool flushToDisk) => _owner.Flush();

        public void Dispose()
        {
        }
    }
}
