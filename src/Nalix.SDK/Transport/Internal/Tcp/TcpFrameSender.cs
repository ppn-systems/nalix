// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Transforms;
using Nalix.Environment.Configuration;
using Nalix.Environment.Fragments;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.Environment.Sequencing;
using Nalix.SDK.Options;

namespace Nalix.SDK.Transport.Internal.Tcp;

internal sealed class TcpFrameSender : IDisposable
{
    private const int MaxTcpFrameLength = ushort.MaxValue;
    private const int HeaderSize = TcpSession.HeaderSize;

    private readonly Func<Socket> _getSocket;
#pragma warning disable CA2213 // _sendLock never allocates an OS WaitHandle and must stay undisposed so in-flight WaitAsync waiters can drain on teardown.
    private readonly SemaphoreSlim _sendLock;
#pragma warning restore CA2213
    private readonly TcpOutput _output;
    private readonly SequenceCounter _sequence;
    internal SequenceCounter Sequence => _sequence;
    private readonly Action<Exception, Socket?> _onError;

    private readonly SessionState _state;
    private readonly TransportOptions _options;
    private readonly FragmentOptions _fragmentOptions;

    private int _disposed;

    public TcpFrameSender(
        Func<Socket> getSocket,
        TransportOptions options,
        SessionState state,
        Action<Exception, Socket?> onError)
    {
        _sendLock = new(1, 1);
        _sequence = new SequenceCounter();
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _fragmentOptions = ConfigurationManager.Instance.Get<FragmentOptions>();
        _getSocket = getSocket ?? throw new ArgumentNullException(nameof(getSocket));
        _onError = onError ?? throw new ArgumentNullException(nameof(onError));
        _output = new TcpOutput(_onError);
    }

    #region Public Send APIs

    public bool Send(ReadOnlySpan<byte> data, bool encrypt = true)
        => this.Send(this.CopyWithHeadroom(data), encrypt);

    public bool Send(IBufferLease lease, bool encrypt = true)
        => this.SEND_CORE(lease, encrypt, sync: true, default).GetAwaiter().GetResult();

    public Task<bool> SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
        => this.SendAsync(this.CopyWithHeadroom(payload.Span), encrypt, ct);

    public Task<bool> SendAsync(IBufferLease lease, bool? encrypt = null, CancellationToken ct = default)
        => this.SEND_CORE(lease, encrypt ?? _state.EncryptionEnabled, sync: false, ct);

    /// <summary>
    /// Sends <paramref name="lease"/> and runs <paramref name="afterWrite"/> while still holding the send lock, so no
    /// other frame is encrypted or written between the two. Used by rekey to switch the key right after the
    /// SESSION_REKEY frame, before any later frame is encrypted.
    /// </summary>
    internal Task<bool> SendThenAsync(IBufferLease lease, bool encrypt, Action afterWrite, CancellationToken ct)
        => this.SEND_CORE(lease, encrypt, sync: false, ct, afterWrite);

    /// <inheritdoc cref="TcpOutput.DrainAsync"/>
    internal Task DrainAsync(Socket socket) => _output.DrainAsync(socket);

    /// <inheritdoc cref="TcpOutput.HeldBytes"/>
    internal int HeldBytes => _output.HeldBytes;

    #endregion

    #region Core Implementation

    private BufferLease CopyWithHeadroom(ReadOnlySpan<byte> payload)
    {
        // A fragmented payload never uses the headroom, and at the size of a pool bucket it would double the rent.
        int headroom = payload.Length < _fragmentOptions.MaxChunkSize ? BufferLease.TransportHeadroom : 0;
        BufferLease lease = BufferLease.Rent(payload.Length, zeroOnDispose: false, headroom);
        payload.CopyTo(lease.SpanFull);
        lease.CommitLength(payload.Length);
        return lease;
    }

    private async Task<bool> SEND_CORE(IBufferLease lease, bool encrypt, bool sync, CancellationToken ct, Action? afterWrite = null)
    {
        IBufferLease current = lease;

        Socket? originatingSocket = null;

        // [SECURITY] The caller's lease is the plaintext of an encrypted frame. The pool does not
        // clear arrays on return, so mark it for scrubbing before anything can throw.
        if (encrypt && lease is BufferLease plaintextLease)
        {
            plaintextLease.ZeroOnDispose = true;
        }

        bool lockTaken = false;
        bool writeStarted = false;
        bool tooLarge = false;
        bool isWriter = false;
        bool written = false;
        byte[]? rented = null;
        try
        {
            // The send lock covers encryption as well as the write: frames reach the wire in the order of their
            // sequence numbers and of the key they were encrypted with, so a key switch (rekey) can never let an
            // older-key frame follow the switch.
            if (sync)
            {
#pragma warning disable CA1849 // The synchronous Send() API takes this path; it must not await.
                _sendLock.Wait(ct);
#pragma warning restore CA1849
            }
            else
            {
                await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            }

            lockTaken = true;

            // Captured after acquiring the send lock so a fast reconnect racing this waiter cannot
            // cause an error handler or failure path to report or close a stale socket.
            originatingSocket = _getSocket();

            if (encrypt && _sequence.IsApproachingOverflow())
            {
                throw new CipherException(
                    "Send sequence counter is approaching overflow. Key rotation is required before it wraps.");
            }

            FramePipeline.ProcessOutbound(
                ref current,
                _options.CompressionEnabled,
                _options.CompressionThreshold,
                encrypt,
                _state.Secret.AsSpan(),
                encrypt ? _sequence.Next() : null,
                _options.Algorithm);

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Frames.Sent) && current.Length >= Nalix.Abstractions.Networking.Packets.PacketConstants.HeaderSize)
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Frames.Sent, new DiagnosticLog("SDK.TcpFrameSender:Send", $"sent transport=tcp opcode=0x{System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(current.Span):X4} length={current.Length} encrypted={encrypt}"));
            }

            if (current.Length > _fragmentOptions.MaxPayloadSize)
            {
                // The caller's frame is too large to send; nothing was written, so the connection itself is fine and
                // must stay open. Report it to the caller instead of treating it as a transport failure.
                tooLarge = true;
                throw new ArgumentOutOfRangeException(
                    nameof(lease), current.Length, $"Payload exceeds maximum allowed size {_fragmentOptions.MaxPayloadSize}.");
            }

            // A disposed sender belongs to a disposed session: the frame is not sent, but nothing failed, so report
            // it as not sent instead of raising the session's OnError after it was disposed (as WsFrameSender does).
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (afterWrite is not null || current.Length >= _fragmentOptions.MaxChunkSize || HeaderSize + current.Length > TcpOutput.MaxFrameLength)
            {
                // Written from this sender's own buffer, with the send lock held and nothing left in the output.
                while (_output.WhenIdle() is { } busy)
                {
                    await WAIT(busy, sync, ct).ConfigureAwait(false);
                }

                writeStarted = true;
                bool sent = current.Length >= _fragmentOptions.MaxChunkSize
                    ? await this.SEND_FRAGMENTED_ASYNC(current.Memory, sync, ct).ConfigureAwait(false)
                    : await this.SEND_SINGLE_FRAME_ASYNC(current, sync, ct).ConfigureAwait(false);

                if (sent)
                {
                    afterWrite?.Invoke();
                }

                return sent;
            }

            ArraySegment<byte> frame = PREPEND_LENGTH(current, out rented);
            while (true)
            {
                if (Volatile.Read(ref _disposed) != 0 || !IsConnected(originatingSocket))
                {
                    return false;
                }

                TcpOutput.Admission admission = _output.Offer(originatingSocket, frame, out Task? change);
                if (admission == TcpOutput.Admission.Accepted)
                {
                    return true;
                }

                if (admission == TcpOutput.Admission.Write)
                {
                    break;
                }

                await WAIT(change!, sync, ct).ConfigureAwait(false);
            }

            // Nobody else writes: let the next sender in, which leaves its frame in the output, and write this one.
            isWriter = true;
            writeStarted = true;
            lockTaken = false;
            _ = _sendLock.Release();

            written = sync
                ? SEND_LOOP(originatingSocket, frame)
                : await SEND_LOOP_ASYNC(originatingSocket, frame, ct).ConfigureAwait(false);
            return written;
        }
        catch (OperationCanceledException) when (!writeStarted)
        {
            return false;
        }
        catch (ArgumentOutOfRangeException) when (tooLarge)
        {
            throw;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            _onError?.Invoke(ex, originatingSocket);
            return false;
        }
        finally
        {
            if (lockTaken)
            {
                _ = _sendLock.Release();
            }

            // After the catch above has reported a failed write: the session has then given the socket up.
            if (isWriter)
            {
                if (written)
                {
                    _output.Release();
                }
                else
                {
                    _output.Abort();
                }
            }

            if (rented is not null)
            {
                BufferLease.ByteArrayPool.Return(rented);
            }

            if (!ReferenceEquals(current, lease))
            {
                current.Dispose();
            }

            lease.Dispose();
        }
    }

    private static Task WAIT(Task change, bool sync, CancellationToken ct)
    {
        if (!sync)
        {
            return change.WaitAsync(ct);
        }

#pragma warning disable CA1849 // The synchronous Send() API takes this path; it must not await.
        change.Wait(ct);
#pragma warning restore CA1849
        return Task.CompletedTask;
    }

    // Puts the length in front of the payload, in its headroom when it has some. The sender owns the lease it was given
    // and any it got from the pipeline, so it may write into their headroom.
    private static ArraySegment<byte> PREPEND_LENGTH([Borrowed] IBufferLease payload, out byte[]? rented)
    {
        int totalLen = HeaderSize + payload.Length;
        if (totalLen > MaxTcpFrameLength)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"Frame too large: {totalLen}");
        }

        rented = null;
        if (payload is not BufferLease lease || !lease.TryGetSegmentWithHeader(HeaderSize, out ArraySegment<byte> frame))
        {
            rented = BufferLease.ByteArrayPool.Rent(totalLen);
            payload.Span.CopyTo(rented.AsSpan(HeaderSize));
            frame = new ArraySegment<byte>(rented, 0, totalLen);
        }

        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)totalLen);
        return frame;
    }

    private async Task<bool> SEND_SINGLE_FRAME_ASYNC([Borrowed] IBufferLease payload, bool sync, CancellationToken ct)
    {
        ArraySegment<byte> frame = PREPEND_LENGTH(payload, out byte[]? rented);
        try
        {
            return sync
                ? this.SEND_RAW(frame)
                : await this.SEND_RAW_ASYNC(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            if (rented is not null)
            {
                BufferLease.ByteArrayPool.Return(rented);
            }
        }
    }

    private async Task<bool> SEND_FRAGMENTED_ASYNC(ReadOnlyMemory<byte> payload, bool sync, CancellationToken ct)
    {
        ushort streamId = FragmentStreamId.Next();
        int chunkSize = _fragmentOptions.MaxChunkSize;
        int totalChunks = (payload.Length + chunkSize - 1) / chunkSize;

        for (int i = 0; i < totalChunks; i++)
        {
            int offset = i * chunkSize;
            int chunkLen = Math.Min(chunkSize, payload.Length - offset);
            bool isLast = i == totalChunks - 1;

            FragmentHeader fragHeader = new(streamId, (ushort)i, (ushort)totalChunks, isLast);

            int frameLen = HeaderSize + FragmentHeader.WireSize + chunkLen;

            byte[] frame = BufferLease.ByteArrayPool.Rent(frameLen);
            try
            {
                BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frameLen);
                fragHeader.WriteTo(frame.AsSpan(HeaderSize));
                payload.Span.Slice(offset, chunkLen).CopyTo(frame.AsSpan(HeaderSize + FragmentHeader.WireSize));

                bool sent = sync
                    ? this.SEND_RAW(frame.AsMemory(0, frameLen))
                    : await this.SEND_RAW_ASYNC(frame.AsMemory(0, frameLen), ct).ConfigureAwait(false);

                if (!sent)
                {
                    return false;
                }
            }
            finally
            {
                BufferLease.ByteArrayPool.Return(frame);
            }
        }

        return true;
    }

    #endregion

    #region Low-level Send

    // The caller (SEND_CORE) holds the send lock and the output is idle.
    private bool SEND_RAW(ReadOnlyMemory<byte> frame)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Socket? socket = _getSocket();
        return IsConnected(socket) && SEND_LOOP(socket, frame.Span);
    }

    // The caller (SEND_CORE) holds the send lock and the output is idle.
    private Task<bool> SEND_RAW_ASYNC(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Socket? socket = _getSocket();
        return IsConnected(socket) ? SEND_LOOP_ASYNC(socket, frame, ct) : Task.FromResult(false);
    }

    // No connected socket: the session is disconnected, or a connect is still in progress (ConnectAsync publishes the
    // socket before it connects). The frame cannot be sent, but nothing failed on a live connection, so it is reported
    // as not sent rather than as an error: an error tears down the current socket, which would abort that connect and
    // raise OnDisconnected for a connection that never opened.
    private static bool IsConnected([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Socket? socket) => socket is { Connected: true };

    private static bool SEND_LOOP(Socket socket, ReadOnlySpan<byte> frame)
    {
        while (!frame.IsEmpty)
        {
            int n = socket.Send(frame);
            if (n == 0)
            {
                throw new SocketException((int)SocketError.ConnectionReset);
            }

            frame = frame[n..];
        }
        return true;
    }

    internal static async Task<bool> SEND_LOOP_ASYNC(Socket socket, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        while (!frame.IsEmpty)
        {
            int n = await socket.SendAsync(frame, SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new SocketException((int)SocketError.ConnectionReset);
            }

            frame = frame[n..];
        }
        return true;
    }

    #endregion

    public void Dispose() => _ = Interlocked.CompareExchange(ref _disposed, 1, 0);
}
