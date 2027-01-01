// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// A committed snapshot file kept open so evicted <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> pages
/// can be faulted straight from their snapshot block.
/// </summary>
/// <remarks>
/// The source is reference counted: every table that has pages pointing into the file holds one reference, and the
/// creator holds one until it has handed the source to those tables. The file handle closes (and the name stops being
/// pinned against snapshot pruning) when the last reference is released.
/// </remarks>
internal sealed class SnapshotPageSource
{
    private IStorageFile? _file;
    private readonly Action<SnapshotPageSource>? _onClosed;
    private readonly Lock _gate = new();
    private int _refCount = 1;
    private bool _closed;

    public SnapshotPageSource(string fileName, IStorageFile file, Action<SnapshotPageSource>? onClosed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(file);

        this.FileName = fileName;
        this.FileLength = file.Length;
        _file = file;
        _onClosed = onClosed;
    }

    /// <summary>Gets the snapshot file name on the storage device.</summary>
    public string FileName { get; }

    /// <summary>Gets the length of the snapshot file when it was opened (the file is immutable once committed).</summary>
    public long FileLength { get; }

    /// <summary>Takes one more reference.</summary>
    public void AddRef()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _refCount++;
        }
    }

    /// <summary>Drops one reference and closes the file when it was the last.</summary>
    public void Release()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            if (--_refCount > 0)
            {
                return;
            }

            _closed = true;
            _file?.Dispose();
            _file = null;
        }

        _onClosed?.Invoke(this);
    }

    /// <summary>Temporarily closes the underlying handle during full encryption key rotation.</summary>
    public void Suspend()
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _file?.Dispose();
            _file = null;
        }
    }

    /// <summary>Reopens the underlying handle after encryption key rotation completes.</summary>
    public void Resume(IStorageDevice device)
    {
        lock (_gate)
        {
            if (_closed || _file is not null)
            {
                return;
            }

            _file = device.OpenFile(this.FileName, writable: false);
        }
    }

    /// <summary>
    /// Reads one page block into a pooled buffer (returned to <see cref="BufferLease.ByteArrayPool"/> by the caller)
    /// and verifies it against the checksum recorded in the snapshot directory.
    /// </summary>
    public byte[] RentBlock(long offset, int length, uint expectedHash)
    {
        if (offset < SnapshotChunkWriter.HeaderSize || length <= 0 || offset + length > this.FileLength)
        {
            throw new DatabaseCorruptionException($"Snapshot '{this.FileName}' references a page block outside the file ({offset}+{length}).");
        }

        byte[] buffer = BufferLease.ByteArrayPool.Rent(length);
        try
        {
            int read;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_file is null)
                {
                    throw new InvalidOperationException($"Snapshot '{this.FileName}' handle is suspended.");
                }

                read = _file.ReadAt(offset, buffer.AsSpan(0, length));
            }

            if (read != length)
            {
                throw new DatabaseCorruptionException($"Snapshot '{this.FileName}' has a truncated page block at offset {offset}.");
            }

            if (XxHash32.Compute(buffer.AsSpan(0, length)) != expectedHash)
            {
                throw new DatabaseCorruptionException($"Snapshot '{this.FileName}' page block at offset {offset} failed its XxHash32 integrity check.");
            }

            return buffer;
        }
        catch
        {
            BufferLease.ByteArrayPool.Return(buffer);
            throw;
        }
    }

    /// <summary>
    /// Verifies the <c>XxHash32</c> checksum of one snapshot block without retaining its bytes.
    /// </summary>
    public void VerifyBlock(long offset, int length, uint expectedHash)
    {
        byte[] buffer = this.RentBlock(offset, length, expectedHash);
        BufferLease.ByteArrayPool.Return(buffer);
    }
}

/// <summary>
/// Location of a page block inside a committed snapshot, as recorded in the table's page directory.
/// </summary>
internal readonly record struct SnapshotPageBlock(SnapshotPageSource Source, long Offset, int Length, uint Hash);
