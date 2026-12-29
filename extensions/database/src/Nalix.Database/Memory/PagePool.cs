// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Collections.Concurrent;

namespace Nalix.Database.Memory;

/// <summary>
/// Pools fixed-size byte slabs for <see cref="DataPage"/> instances backed by <see cref="ArrayPool{T}.Shared"/>.
/// </summary>
public sealed class PagePool : IDisposable
{
    private readonly ConcurrentBag<byte[]> _freeSlabs = new();
    private readonly int _maxCachedSlabs;
    private int _cachedCount;
    private int _disposed;

    /// <summary>
    /// Gets the fixed byte size of every page slab managed by this pool.
    /// </summary>
    public int PageSizeBytes { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="PagePool"/> class.
    /// </summary>
    /// <param name="pageSizeBytes">The fixed page size in bytes (at least 4096).</param>
    /// <param name="maxCachedSlabs">Maximum number of freed slabs retained locally before returning to <see cref="ArrayPool{T}.Shared"/>.</param>
    public PagePool(int pageSizeBytes = 65536, int maxCachedSlabs = 128)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSizeBytes, 4096);
        ArgumentOutOfRangeException.ThrowIfNegative(maxCachedSlabs);

        this.PageSizeBytes = pageSizeBytes;
        _maxCachedSlabs = maxCachedSlabs;
    }

    /// <summary>
    /// Rents a zero-initialized page slab of <see cref="PageSizeBytes"/> bytes.
    /// </summary>
    /// <returns>A byte array of at least <see cref="PageSizeBytes"/> bytes.</returns>
    public byte[] Rent()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_freeSlabs.TryTake(out byte[]? slab))
        {
            _ = Interlocked.Decrement(ref _cachedCount);
            Array.Clear(slab, 0, this.PageSizeBytes);
            return slab;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(this.PageSizeBytes);
        Array.Clear(rented, 0, this.PageSizeBytes);
        return rented;
    }

    /// <summary>
    /// Returns a page slab to the pool.
    /// </summary>
    /// <param name="slab">The slab previously rented from this pool.</param>
    public void Return(byte[] slab)
    {
        ArgumentNullException.ThrowIfNull(slab);

        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Increment(ref _cachedCount) > _maxCachedSlabs)
        {
            _ = Interlocked.Decrement(ref _cachedCount);
            ArrayPool<byte>.Shared.Return(slab);
            return;
        }

        _freeSlabs.Add(slab);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        while (_freeSlabs.TryTake(out byte[]? slab))
        {
            _ = Interlocked.Decrement(ref _cachedCount);
            ArrayPool<byte>.Shared.Return(slab);
        }
    }
}
