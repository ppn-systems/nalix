// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace Nalix.Database.Internal.Collections;

/// <summary>
/// Stack-hosted growable buffer backed by <see cref="ArrayPool{T}.Shared"/> to avoid temporary list/array heap allocations.
/// </summary>
/// <typeparam name="T">The buffered element type.</typeparam>
internal struct PooledValueBuffer<T> : IDisposable
{
    private T[]? _buffer;
    private int _count;

    public readonly int Count => _count;

    public readonly ReadOnlySpan<T> Span => _buffer is null ? ReadOnlySpan<T>.Empty : _buffer.AsSpan(0, _count);

    public readonly Span<T> MutableSpan => _buffer is null ? Span<T>.Empty : _buffer.AsSpan(0, _count);

    public PooledValueBuffer(int initialCapacity)
    {
        _buffer = initialCapacity > 0 ? ArrayPool<T>.Shared.Rent(initialCapacity) : null;
        _count = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(in T item)
    {
        if (_buffer is null)
        {
            _buffer = ArrayPool<T>.Shared.Rent(16);
        }
        else if (_count == _buffer.Length)
        {
            T[] grown = ArrayPool<T>.Shared.Rent(_buffer.Length * 2);
            Array.Copy(_buffer, grown, _count);
            ArrayPool<T>.Shared.Return(_buffer, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            _buffer = grown;
        }

        _buffer[_count++] = item;
    }

    public readonly T[] ToArray()
        => _count == 0 ? [] : this.Span.ToArray();

    public void Dispose()
    {
        if (_buffer is not null)
        {
            ArrayPool<T>.Shared.Return(_buffer, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
            _buffer = null;
            _count = 0;
        }
    }
}
