// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Memory;

namespace Nalix.SDK.Transport.Internal.Tcp;

/// <summary>
/// The output of a TCP session: the right to write to the socket, and the frames accepted while somebody else writes.
/// </summary>
/// <remarks>
/// One writer at a time. A sender that finds nobody writing writes its own frame. An asynchronous sender of a short
/// frame that finds somebody writing leaves a copy here and is done; when the writer's frame is out, one work item
/// (this object) writes what has gathered with one call, until nothing is left. Every byte held belongs to the socket
/// the current writer claimed.
/// <para>
/// <see cref="Offer"/> and <see cref="WhenIdle"/> are only called under the send lock, which is what makes their order
/// the order on the wire.
/// </para>
/// </remarks>
internal sealed class TcpOutput : IThreadPoolWorkItem
{
    /// <summary>A longer frame is not copied: its sender waits for the output to empty and writes it itself.</summary>
    internal const int MaxFrameLength = 4 * 1024;

    // The most bytes that gather; a second buffer of this size can be on its way to the socket at the same time. One
    // write of this size is already cheap per frame, and more would only let a peer that reads slowly keep more memory,
    // and more of what was reported as sent, on this side of the socket.
    internal const int Capacity = 64 * 1024;

    // How long a disconnect waits for the frames held to reach the socket; a peer that does not read ends the wait.
    internal const int DrainTimeoutMs = 1000;

    // Idle: nobody writes, nothing is held. Writing: somebody writes. Watched: somebody writes, and on finishing it has to
    // look under the gate, because there are frames to write or somebody waits.
    private const int Idle = 0;
    private const int Writing = 1;
    private const int Watched = 2;

    private readonly Lock _gate = new();
    private readonly Action<Exception, Socket?> _onError;

    private int _state;
    private Socket? _socket;
    private Socket? _closing;
    private byte[]? _buffer;
    private int _count;
    private bool _flushing;
    private TaskCompletionSource? _changed;

    public TcpOutput(Action<Exception, Socket?> onError) => _onError = onError;

    /// <summary>The number of bytes accepted and not yet handed to the socket.</summary>
    internal int HeldBytes => Volatile.Read(ref _count);

    /// <summary>Takes <paramref name="frame"/>, a whole frame with its length in front, or the right to write it.</summary>
    /// <param name="socket">The connected socket the frame is for.</param>
    /// <param name="frame">The frame.</param>
    /// <param name="change">For <see cref="Admission.Wait"/>, completes when it is worth offering the frame again.</param>
    public Admission Offer(Socket socket, ReadOnlySpan<byte> frame, out Task? change)
    {
        change = null;

        // Nobody else can leave Idle while the caller holds the send lock, so claiming needs no lock of its own.
        if (Volatile.Read(ref _state) == Idle)
        {
            return this.CLAIM(socket);
        }

        lock (_gate)
        {
            int state = Interlocked.CompareExchange(ref _state, Watched, Writing);
            if (state == Idle)
            {
                return this.CLAIM(socket);
            }

            if (!ReferenceEquals(socket, _socket) || ReferenceEquals(socket, _closing) || frame.Length > Capacity - _count)
            {
                change = this.NEXT_CHANGE();
                return Admission.Wait;
            }

            _buffer ??= BufferLease.ByteArrayPool.Rent(Capacity);
            frame.CopyTo(_buffer.AsSpan(_count));
            _count += frame.Length;
            return Admission.Accepted;
        }
    }

    /// <summary>
    /// Returns <see langword="null"/> when nobody writes and nothing is held, so the caller may write to the socket for
    /// as long as it holds the send lock. Otherwise a task that completes when it is worth asking again.
    /// </summary>
    public Task? WhenIdle()
    {
        if (Volatile.Read(ref _state) == Idle)
        {
            return null;
        }

        lock (_gate)
        {
            return Interlocked.CompareExchange(ref _state, Watched, Writing) == Idle ? null : this.NEXT_CHANGE();
        }
    }

    /// <summary>The frame of the sender that claimed the output is on the socket.</summary>
    public void Release()
    {
        if (Interlocked.CompareExchange(ref _state, Idle, Writing) == Writing)
        {
            return;
        }

        lock (_gate)
        {
            if (_count == 0)
            {
                this.BECOME_IDLE();
                return;
            }
        }

        _ = ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
    }

    /// <summary>
    /// The writer failed. The stream may hold part of a frame, so what is held is thrown away. The caller reports the
    /// failure first: nothing may claim the output for the same socket before the session has given it up.
    /// </summary>
    public void Abort()
    {
        lock (_gate)
        {
            if (_buffer is not null)
            {
                BufferLease.ByteArrayPool.Return(_buffer);
                _buffer = null;
                _count = 0;
            }

            _flushing = false;
            this.BECOME_IDLE();
        }
    }

    /// <summary>
    /// Stops accepting frames for <paramref name="socket"/> and waits, for a bounded time, until those already
    /// accepted are on it. Called before the socket is shut down.
    /// </summary>
    public Task DrainAsync(Socket socket)
    {
        lock (_gate)
        {
            _closing = socket;
            return this.HOLDS(socket) ? this.DRAIN_CORE_ASYNC(socket) : Task.CompletedTask;
        }
    }

    void IThreadPoolWorkItem.Execute() => _ = this.FLUSH_ASYNC();

    // The caller holds the gate.
    private bool HOLDS(Socket socket) => ReferenceEquals(socket, _socket) && (_count != 0 || _flushing);

    private async Task DRAIN_CORE_ASYNC(Socket socket)
    {
        using CancellationTokenSource timeout = new(DrainTimeoutMs);
        try
        {
            while (true)
            {
                Task change;
                lock (_gate)
                {
                    if (!this.HOLDS(socket))
                    {
                        return;
                    }

                    change = this.NEXT_CHANGE();
                }

                await change.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The peer does not read. Shutting the socket down ends the write.
        }
    }

    private async Task FLUSH_ASYNC()
    {
        while (true)
        {
            byte[] buffer;
            int count;
            Socket socket;
            lock (_gate)
            {
                _flushing = false;
                if (_count == 0)
                {
                    this.BECOME_IDLE();
                    return;
                }

                buffer = _buffer!;
                count = _count;
                socket = _socket!;
                _buffer = null;
                _count = 0;
                _flushing = true;
                this.SIGNAL();
            }

            try
            {
                _ = await TcpFrameSender.SEND_LOOP_ASYNC(socket, buffer.AsMemory(0, count), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                try
                {
                    _onError(ex, socket);
                }
                finally
                {
                    this.Abort();
                }

                return;
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(buffer);
            }
        }
    }

    private Admission CLAIM(Socket socket)
    {
        _socket = socket;
        Volatile.Write(ref _state, Writing);
        return Admission.Write;
    }

    // The caller holds the gate.
    private Task NEXT_CHANGE() => (_changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    // The caller holds the gate.
    private void SIGNAL()
    {
        _ = _changed?.TrySetResult();
        _changed = null;
    }

    // The caller holds the gate.
    private void BECOME_IDLE()
    {
        Volatile.Write(ref _state, Idle);
        this.SIGNAL();
    }

    /// <summary>What <see cref="Offer"/> did with a frame.</summary>
    internal enum Admission
    {
        /// <summary>The caller is the writer now: it writes the frame, then calls <see cref="Release"/> or <see cref="Abort"/>.</summary>
        Write,

        /// <summary>A copy of the frame is held; it counts as sent.</summary>
        Accepted,

        /// <summary>There is no room, or the output cannot take frames for this socket now.</summary>
        Wait,
    }
}
