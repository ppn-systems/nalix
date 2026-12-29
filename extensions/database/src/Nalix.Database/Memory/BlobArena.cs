// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Text;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Memory;

/// <summary>
/// Segmented off-GC-row arena storing variable-length UTF-8 strings and binary payloads
/// referenced by compact <see cref="BlobHandle"/> values.
/// </summary>
public sealed class BlobArena : IRowBlobReader, IRowBlobWriter, IDisposable
{
    private readonly List<byte[]> _segments = [];
    private readonly int _defaultSegmentBytes;
    private int _currentOffset;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="BlobArena"/> class.
    /// </summary>
    /// <param name="defaultSegmentBytes">The minimum byte capacity of each newly allocated slab.</param>
    public BlobArena(int defaultSegmentBytes = 262144)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(defaultSegmentBytes, 4096);
        _defaultSegmentBytes = defaultSegmentBytes;
    }

    /// <inheritdoc/>
    public BlobHandle WriteBlob(ReadOnlySpan<byte> source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (source.IsEmpty)
        {
            return BlobHandle.Empty;
        }

        (uint segmentId, int offset, byte[] segment) = this.ALLOCATE_SPAN(source.Length);
        source.CopyTo(segment.AsSpan(offset, source.Length));
        return new BlobHandle(segmentId, offset, source.Length);
    }

    /// <inheritdoc/>
    public BlobHandle WriteString(string? value)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrEmpty(value))
        {
            return BlobHandle.Empty;
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        (uint segmentId, int offset, byte[] segment) = this.ALLOCATE_SPAN(byteCount);
        _ = Encoding.UTF8.GetBytes(value.AsSpan(), segment.AsSpan(offset, byteCount));
        return new BlobHandle(segmentId, offset, byteCount);
    }

    /// <inheritdoc/>
    public ReadOnlySpan<byte> ReadBlob(BlobHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (handle.IsEmpty)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        int segIndex = checked((int)handle.SegmentId - 1);
        byte[] segment = _segments[segIndex];
        return segment.AsSpan(handle.Offset, handle.Length);
    }

    /// <inheritdoc/>
    public string ReadString(BlobHandle handle)
    {
        ReadOnlySpan<byte> bytes = this.ReadBlob(handle);
        return bytes.IsEmpty ? string.Empty : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// Clears all stored segments and returns rented slabs to <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public void Clear()
    {
        for (int i = 0; i < _segments.Count; i++)
        {
            ArrayPool<byte>.Shared.Return(_segments[i]);
        }

        _segments.Clear();
        _currentOffset = 0;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        this.Clear();
    }

    private (uint SegmentId, int Offset, byte[] Segment) ALLOCATE_SPAN(int length)
    {
        if (_segments.Count == 0 || _currentOffset + length > _segments[^1].Length)
        {
            int allocSize = Math.Max(_defaultSegmentBytes, length);
            byte[] next = ArrayPool<byte>.Shared.Rent(allocSize);
            _segments.Add(next);
            _currentOffset = 0;
        }

        byte[] current = _segments[^1];
        int offset = _currentOffset;
        _currentOffset += length;
        return ((uint)_segments.Count, offset, current);
    }
}
