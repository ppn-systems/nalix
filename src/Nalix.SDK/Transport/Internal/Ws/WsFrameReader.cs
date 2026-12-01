// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Transforms;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.Environment.Sequencing;
using Nalix.SDK.Options;

namespace Nalix.SDK.Transport.Internal.Ws;

internal sealed class WsFrameReader : IDisposable
{
    private static readonly SequenceOptions s_sequenceOptions = ConfigurationManager.Instance.Get<SequenceOptions>();

    private readonly Action<Exception, ClientWebSocket?> _onError;
    private readonly Action<IBufferLease> _onMessage;
    private readonly Func<ClientWebSocket> _getSocket;

    private readonly SessionState _state;
    private readonly SequenceCounter _sequence;
    internal SequenceCounter Sequence => _sequence;
    private readonly TransportOptions _options;
    private readonly WebSocketTransportOptions _webSocketOptions;

    private int _disposed;

    public WsFrameReader(
        Func<ClientWebSocket> getSocket,
        TransportOptions options,
        SessionState state,
        WebSocketTransportOptions webSocketOptions,
        Action<IBufferLease> onMessage,
        Action<Exception, ClientWebSocket?> onError)
    {
        _sequence = new SequenceCounter();
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _webSocketOptions = webSocketOptions ?? throw new ArgumentNullException(nameof(webSocketOptions));
        _getSocket = getSocket ?? throw new ArgumentNullException(nameof(getSocket));
        _onMessage = onMessage ?? throw new ArgumentNullException(nameof(onMessage));
        _onError = onError ?? throw new ArgumentNullException(nameof(onError));
    }

    public async Task ReceiveLoopAsync(CancellationToken ct)
    {
        ClientWebSocket socket = _getSocket();
        byte[] buffer = BufferLease.ByteArrayPool.Rent(8192);
        Exception? disconnectReason = null;

        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    disconnectReason = new WebSocketException(
                        WebSocketError.ConnectionClosedPrematurely,
                        $"The WebSocket session was closed by the remote host (close status {(int?)result.CloseStatus ?? 1005}: {result.CloseStatusDescription}).");
                    break;
                }

                if (result.EndOfMessage)
                {
                    // Fast path: the whole message fits in the rented buffer
                    if (result.Count > _webSocketOptions.MaxMessageSize)
                    {
                        throw new InvalidOperationException(
                            $"WebSocket message size {result.Count} exceeds maximum {_webSocketOptions.MaxMessageSize}.");
                    }

                    this.PROCESS_FRAME(buffer.AsSpan(0, result.Count), socket);
                }
                else
                {
                    // Slow path: large message spanning multiple frames
                    Exception? largeCloseReason = await this.RECEIVE_LARGE_FRAME_ASYNC(socket, buffer, result.Count, ct).ConfigureAwait(false);
                    if (largeCloseReason is not null)
                    {
                        disconnectReason = largeCloseReason;
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            disconnectReason = ex;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            disconnectReason = ex;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(buffer);
            if (disconnectReason != null)
            {
                _onError?.Invoke(disconnectReason, socket);
            }
            else if (!ct.IsCancellationRequested)
            {
                _onError?.Invoke(new WebSocketException(WebSocketError.ConnectionClosedPrematurely, "The WebSocket session was disconnected."), socket);
            }
        }
    }

    private async Task<Exception?> RECEIVE_LARGE_FRAME_ASYNC(ClientWebSocket socket, byte[] initialBuffer, int initialCount, CancellationToken ct)
    {
        int maxMessageSize = _webSocketOptions.MaxMessageSize;
        if (initialCount > maxMessageSize)
        {
            throw new InvalidOperationException(
                $"WebSocket message size {initialCount} exceeds maximum {maxMessageSize}.");
        }

        int capacity = Math.Min(maxMessageSize, Math.Max(initialCount * 2, 65536));
        byte[] assembled = BufferLease.ByteArrayPool.Rent(capacity);
        int total = initialCount;
        initialBuffer.AsSpan(0, initialCount).CopyTo(assembled);

        try
        {
            WebSocketReceiveResult result;
            do
            {
                int available = assembled.Length - total;
                if (available == 0)
                {
                    if (assembled.Length >= maxMessageSize)
                    {
                        // Buffer is already at MaxMessageSize; read into initialBuffer to detect Close or overflow.
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(initialBuffer), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            return new WebSocketException(
                                WebSocketError.ConnectionClosedPrematurely,
                                $"The WebSocket session was closed by the remote host (close status {(int?)result.CloseStatus ?? 1005}: {result.CloseStatusDescription}).");
                        }

                        if (result.Count > 0 || !result.EndOfMessage)
                        {
                            throw new InvalidOperationException(
                                $"WebSocket message size {total + result.Count} exceeds maximum {maxMessageSize}.");
                        }

                        break;
                    }

                    int nextCapacity = Math.Min(maxMessageSize, Math.Max(assembled.Length * 2, total + 65536));
                    byte[] grown = BufferLease.ByteArrayPool.Rent(nextCapacity);
                    assembled.AsSpan(0, total).CopyTo(grown);
                    BufferLease.ByteArrayPool.Return(assembled);
                    assembled = grown;
                    available = assembled.Length - total;
                }

                result = await socket.ReceiveAsync(new ArraySegment<byte>(assembled, total, available), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return new WebSocketException(
                        WebSocketError.ConnectionClosedPrematurely,
                        $"The WebSocket session was closed by the remote host (close status {(int?)result.CloseStatus ?? 1005}: {result.CloseStatusDescription}).");
                }

                total += result.Count;
                if (total > maxMessageSize)
                {
                    throw new InvalidOperationException(
                        $"WebSocket message size {total} exceeds maximum {maxMessageSize}.");
                }
            }
            while (!result.EndOfMessage);

            BufferLease lease = BufferLease.Rent(total);
            assembled.AsSpan(0, total).CopyTo(lease.SpanFull);
            lease.CommitLength(total);

            this.PROCESS_ASSEMBLED_FRAME(lease, socket);
            return null;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(assembled);
        }
    }

    private void PROCESS_FRAME(ReadOnlySpan<byte> frameData, ClientWebSocket socket)
    {
        // WebSocket framing is handled natively by the protocol: the receive loop above already
        // coalesces a message spanning multiple WebSocket frames into one buffer, and the server
        // never emits Nalix fragment chunks over WebSocket. So every frame here is a whole message.
        BufferLease lease = BufferLease.Rent(frameData.Length);
        frameData.CopyTo(lease.SpanFull);
        lease.CommitLength(frameData.Length);

        this.PROCESS_ASSEMBLED_FRAME(lease, socket);
    }

    private void PROCESS_ASSEMBLED_FRAME(IBufferLease lease, ClientWebSocket socket)
    {
        IBufferLease original = lease;
        uint? seq = null;
        try
        {
            FramePipeline.ProcessInbound(
                ref lease,
                _state.Secret.AsSpan(),
                _options.Algorithm,
                out seq);

            if (!_sequence.IsValid(seq, s_sequenceOptions.TcpWindow))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Frames.ReplayRejected))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Frames.ReplayRejected, new DiagnosticLog("SDK.WsFrameReader:Receive", $"replay-rejected transport=websocket seq={seq} current={_sequence.Current()}"));
                }
                if (Codec.DiagnosticsEvents.Source.IsEnabled(Codec.DiagnosticsEvents.Sequence.Rejected))
                {
                    Codec.DiagnosticsEvents.Write(Codec.DiagnosticsEvents.Sequence.Rejected, new
                    {
                        Transport = "WebSocket",
                        ReceivedSeq = seq,
                        CurrentSeq = _sequence.Current()
                    });
                }
                return;
            }

            if (seq.HasValue)
            {
                _sequence.UpdateTo(seq.Value);
            }

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Frames.Received) && lease.Length >= Nalix.Abstractions.Networking.Packets.PacketConstants.HeaderSize)
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Frames.Received, new DiagnosticLog("SDK.WsFrameReader:Receive", $"received transport=websocket opcode=0x{System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(lease.Span):X4} length={lease.Length} seq={seq}"));
            }

            _onMessage(lease);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            // Report the socket this frame was actually read from, not whatever _getSocket()
            // resolves to now — a fast reconnect racing this decode failure can have already moved
            // the field to a newer connection's socket (see the same fix in WsFrameSender.SEND_CORE).
            _onError?.Invoke(ex, socket);
        }
        finally
        {
            if (!ReferenceEquals(lease, original))
            {
                lease.Dispose();
            }

            original.Dispose();
        }
    }

    public void Dispose() => _ = Interlocked.CompareExchange(ref _disposed, 1, 0);
}
