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
    }

    #region Public Send APIs

    public bool Send(ReadOnlySpan<byte> data, bool encrypt = true)
        => this.Send(BufferLease.CopyFrom(data), encrypt);

    public bool Send(IBufferLease lease, bool encrypt = true)
        => this.SEND_CORE(lease, encrypt, sync: true, default).GetAwaiter().GetResult();

    public Task<bool> SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
        => this.SendAsync(BufferLease.CopyFrom(payload.Span), encrypt, ct);

    public Task<bool> SendAsync(IBufferLease lease, bool? encrypt = null, CancellationToken ct = default)
        => this.SEND_CORE(lease, encrypt ?? _state.EncryptionEnabled, sync: false, ct);

    /// <summary>
    /// Sends <paramref name="lease"/> and runs <paramref name="afterWrite"/> while still holding the send lock, so no
    /// other frame is encrypted or written between the two. Used by rekey to switch the key right after the
    /// SESSION_REKEY frame, before any later frame is encrypted.
    /// </summary>
    internal Task<bool> SendThenAsync(IBufferLease lease, bool encrypt, Action afterWrite, CancellationToken ct)
        => this.SEND_CORE(lease, encrypt, sync: false, ct, afterWrite);

    #endregion

    #region Core Implementation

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

            writeStarted = true;
            bool sent = current.Length >= _fragmentOptions.MaxChunkSize
                ? await this.SEND_FRAGMENTED_ASYNC(current.Memory, sync, ct).ConfigureAwait(false)
                : await this.SEND_SINGLE_FRAME_ASYNC(current.Memory, sync, ct).ConfigureAwait(false);

            if (sent)
            {
                afterWrite?.Invoke();
            }

            return sent;
        }
        catch (OperationCanceledException) when (!lockTaken || !writeStarted)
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

            if (!ReferenceEquals(current, lease))
            {
                current.Dispose();
            }

            lease.Dispose();
        }
    }

    private async Task<bool> SEND_SINGLE_FRAME_ASYNC(ReadOnlyMemory<byte> payload, bool sync, CancellationToken ct)
    {
        int totalLen = HeaderSize + payload.Length;
        if (totalLen > MaxTcpFrameLength)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"Frame too large: {totalLen}");
        }

        byte[] frame = BufferLease.ByteArrayPool.Rent(totalLen);
        try
        {
            BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)totalLen);
            payload.Span.CopyTo(frame.AsSpan(HeaderSize));

            return sync
                ? this.SEND_RAW(frame, totalLen)
                : await this.SEND_RAW_ASYNC(frame, totalLen, ct).ConfigureAwait(false);
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(frame);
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
                    ? this.SEND_RAW(frame, frameLen)
                    : await this.SEND_RAW_ASYNC(frame, frameLen, ct).ConfigureAwait(false);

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

    // The caller (SEND_CORE) holds the send lock.
    private bool SEND_RAW(byte[] frame, int length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Socket? socket = _getSocket();
        return IsConnected(socket) && SEND_LOOP(socket, frame, length);
    }

    // The caller (SEND_CORE) holds the send lock.
    private Task<bool> SEND_RAW_ASYNC(byte[] frame, int length, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Socket? socket = _getSocket();
        return IsConnected(socket) ? SEND_LOOP_ASYNC(socket, frame, length, ct) : Task.FromResult(false);
    }

    // No connected socket: the session is disconnected, or a connect is still in progress (ConnectAsync publishes the
    // socket before it connects). The frame cannot be sent, but nothing failed on a live connection, so it is reported
    // as not sent rather than as an error: an error tears down the current socket, which would abort that connect and
    // raise OnDisconnected for a connection that never opened.
    private static bool IsConnected([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Socket? socket) => socket is { Connected: true };

    private static bool SEND_LOOP(Socket socket, byte[] buffer, int length)
    {
        int sent = 0;
        while (sent < length)
        {
            int n = socket.Send(new ReadOnlySpan<byte>(buffer, sent, length - sent));
            if (n == 0)
            {
                throw new SocketException((int)SocketError.ConnectionReset);
            }

            sent += n;
        }
        return true;
    }

    private static async Task<bool> SEND_LOOP_ASYNC(Socket socket, byte[] buffer, int length, CancellationToken ct)
    {
        int sent = 0;
        while (sent < length)
        {
            int n = await socket.SendAsync(new ReadOnlyMemory<byte>(buffer, sent, length - sent), SocketFlags.None, ct)
                                .ConfigureAwait(false);
            if (n == 0)
            {
                throw new SocketException((int)SocketError.ConnectionReset);
            }

            sent += n;
        }
        return true;
    }

    #endregion

    public void Dispose() => _ = Interlocked.CompareExchange(ref _disposed, 1, 0);
}
