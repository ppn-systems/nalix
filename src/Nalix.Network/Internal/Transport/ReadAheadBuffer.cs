// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using Nalix.Environment.Memory;

namespace Nalix.Network.Internal.Transport;

/// <summary>
/// The pooled buffer of the bytes a stream read before its caller asked for them. It is rented only while it holds
/// something. One reader at a time works between <see cref="TryEnter"/> and <see cref="Exit"/>; <see cref="Close"/> may
/// run on any thread, and whoever of the two is last returns the buffer. A mutable struct: keep it in a field that is not
/// read-only.
/// </summary>
internal struct ReadAheadBuffer
{
    /// <summary>The most bytes one read ahead takes.</summary>
    internal const int Size = 8 * 1024;

    private const int Idle = 0;
    private const int Reading = 1;
    private const int Closed = 2;

    private byte[]? _buffer;
    private int _start;
    private int _end;
    private int _state;

    /// <summary>Gets whether bytes are waiting to be taken. For the reader only.</summary>
    public readonly bool HasData => _start != _end;

    /// <summary>Claims the buffer for one read. <see langword="false"/> once it is closed.</summary>
    public bool TryEnter() => Interlocked.CompareExchange(ref _state, Reading, Idle) == Idle;

    /// <summary>Ends a read: an empty buffer goes back to the pool, and so does any buffer closed meanwhile.</summary>
    public void Exit()
    {
        if (_start == _end)
        {
            this.Release();
        }

        if (Interlocked.CompareExchange(ref _state, Idle, Reading) != Reading)
        {
            this.Release();
        }
    }

    /// <summary>Drops what is left. A running read returns the buffer itself when it exits.</summary>
    public void Close()
    {
        if (Interlocked.Exchange(ref _state, Closed) == Idle)
        {
            this.Release();
        }
    }

    /// <summary>Rents the buffer to read into; <see cref="Commit"/> says how much arrived.</summary>
    public Memory<byte> Rent()
    {
        _buffer = BufferLease.ByteArrayPool.Rent(Size);
        return _buffer.AsMemory(0, Size);
    }

    public void Commit(int count) => _end = count;

    /// <summary>Moves as many waiting bytes as fit into <paramref name="destination"/>.</summary>
    public int Take(Span<byte> destination)
    {
        int count = Math.Min(destination.Length, _end - _start);
        _buffer.AsSpan(_start, count).CopyTo(destination);
        _start += count;
        return count;
    }

    private void Release()
    {
        byte[]? buffer = _buffer;
        _buffer = null;
        _start = _end = 0;

        if (buffer is not null)
        {
            BufferLease.ByteArrayPool.Return(buffer);
        }
    }
}
