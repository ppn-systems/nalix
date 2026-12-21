// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Pooling;

/// <summary>
/// A wrapper that ensures a batch of rented packets and their underlying array are returned to their pools upon disposal.
/// It rents its array from the <see cref="ArrayPool{T}"/>; its only allocation is a small object recording whether it was disposed.
/// </summary>
/// <typeparam name="TPacket">The packet type.</typeparam>
public readonly struct PacketBatchScope<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] TPacket> : IDisposable where TPacket : PacketBase<TPacket>, IPacketStaticOpcode, new()
{
    private readonly TPacket[] _buffer;
    private readonly int _count;

    // Shared by every copy of this scope. The array cannot carry the "disposed" mark: once returned, the pool hands it
    // to the next batch, which fills it again, so a late second Dispose would release that batch's packets instead.
    private readonly DisposeState _state;

    /// <summary>
    /// Initializes a new lease for a batch of packets.
    /// </summary>
    /// <param name="count">The number of packets to rent.</param>
    public PacketBatchScope(int count)
    {
        _count = count;
        _state = new DisposeState();
        _buffer = ArrayPool<TPacket>.Shared.Rent(count);
        for (int i = 0; i < count; i++)
        {
            _buffer[i] = PacketBase<TPacket>.Create();
        }
    }

    /// <summary>
    /// Gets the number of valid packets in this batch.
    /// </summary>
    public int Count => _count;

    /// <summary>
    /// Gets the packet at the specified index.
    /// </summary>
    public TPacket this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_count)
            {
                ThrowArgumentOutOfRange_IndexMustBeLess(index);
            }

            return _buffer[index];
        }
    }

    /// <summary>
    /// Gets a <see cref="Span{T}"/> over the rented packets.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<TPacket> AsSpan() => new(_buffer, 0, _count);

    /// <summary>
    /// Gets a <see cref="ReadOnlySpan{T}"/> over the rented packets.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<TPacket> AsReadOnlySpan() => new(_buffer, 0, _count);

    /// <summary>
    /// Returns the packets to their pool and the array to the ArrayPool.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        // A second Dispose (or a copy of this struct being disposed) must do nothing. The array is already back in the
        // ArrayPool then, and may already belong to a newer batch: touching it would release that batch's packets, and
        // returning it twice would hand it to two renters.
        if (_buffer == null || _state is null || Interlocked.Exchange(ref _state.Disposed, 1) != 0)
        {
            return;
        }

        for (int i = 0; i < _count; i++)
        {
            _buffer[i]?.Dispose();
            _buffer[i] = null!; // Clear reference to prevent memory leaks in ArrayPool
        }

        ArrayPool<TPacket>.Shared.Return(_buffer, clearArray: false);
    }

    private sealed class DisposeState
    {
        public int Disposed;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowArgumentOutOfRange_IndexMustBeLess(int index) => throw new ArgumentOutOfRangeException(nameof(index), index, "Index must be non-negative and less than the collection count.");
}
