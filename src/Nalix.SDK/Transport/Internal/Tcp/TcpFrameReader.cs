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

/// <summary>
/// Optimized frame recipient that handles reassembly of fragmented packets,
/// decryption, and decompression of raw network data.
/// </summary>
internal sealed class TcpFrameReader
{
    private static readonly FragmentOptions s_fragmentOptions = ConfigurationManager.Instance.Get<FragmentOptions>();
    private static readonly SequenceOptions s_sequenceOptions = ConfigurationManager.Instance.Get<SequenceOptions>();
    private static readonly SocketException s_frameSizeExceeded = new((int)SocketError.MessageSize);

    private readonly SessionState _state;
    private readonly Func<Socket> _getSocket;
    private readonly SequenceCounter _sequence;
    internal SequenceCounter Sequence => _sequence;
    private readonly TransportOptions _options;
    private readonly Action<Exception, Socket?> _onError;
    private readonly Action<IBufferLease> _onMessage;

    /// <summary>
    /// Initializes a new instance of the <see cref="TcpFrameReader"/> class.
    /// </summary>
    public TcpFrameReader(
        Func<Socket> getSocket,
        TransportOptions options,
        SessionState state,
        Action<IBufferLease> onMessage,
        Action<Exception, Socket?> onError)
    {
        _sequence = new SequenceCounter();
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _onError = onError ?? throw new ArgumentNullException(nameof(onError));
        _getSocket = getSocket ?? throw new ArgumentNullException(nameof(getSocket));
        _onMessage = onMessage ?? throw new ArgumentNullException(nameof(onMessage));
    }

    /// <summary>
    /// Starts the receive loop and continues processing frames until cancellation is requested or a fatal socket error occurs.
    /// </summary>
    /// <param name="token">A cancellation token used to stop the receive loop.</param>
    public async Task ReceiveLoopAsync(CancellationToken token)
    {
        // Captured once for the whole loop, before the outer try, so the outer catch below reports
        // the socket THIS loop is reading from — not whatever _getSocket() resolves to by the time
        // the catch runs, which a fast reconnect racing this failure can have already moved on from.
        Socket? s = null;

        // One per loop: a new loop can start while the old one is still in a handler. Created for the first fragment.
        FragmentAssembler? assembler = null;

        try
        {
            s = _getSocket();
            int readBufferSize = Math.Max(_options.BufferSize, 64 * 1024);
            byte[] readBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(readBufferSize);
            int bufferedOffset = 0;
            int bufferedCount = 0;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        while (bufferedCount >= TcpSession.HeaderSize)
                        {
                            ushort totalLen = BinaryPrimitives.ReadUInt16LittleEndian(
                                readBuffer.AsSpan(bufferedOffset, TcpSession.HeaderSize));
                            // The read buffer always holds a whole frame (it is at least 64 KiB and the length
                            // prefix is a ushort), so only the lower bound needs checking. BufferSize is the
                            // socket buffer size, not a frame size limit.
                            if (totalLen < TcpSession.HeaderSize)
                            {
                                throw s_frameSizeExceeded;
                            }

                            if (bufferedCount < totalLen)
                            {
                                break;
                            }

                            int payloadLen = totalLen - TcpSession.HeaderSize;
                            byte[]? rented = BufferLease.ByteArrayPool.Rent(totalLen);
                            try
                            {
                                readBuffer.AsSpan(bufferedOffset, totalLen).CopyTo(rented.AsSpan(0, totalLen));
                                bufferedOffset += totalLen;
                                bufferedCount -= totalLen;

                                // Ownership of 'rented' is taken by BufferLease.
                                BufferLease lease = BufferLease.TakeOwnership(rented, TcpSession.HeaderSize, payloadLen);
                                rented = null; // Transferred

                                if (FragmentAssembler.IsFragmentedFrame(lease.Span, out FragmentHeader header))
                                {
                                    assembler ??= new FragmentAssembler
                                    {
                                        MaxStreamBytes = s_fragmentOptions.MaxReassemblyBytes,
                                        StreamTimeoutMs = s_fragmentOptions.ReassemblyTimeoutMs
                                    };
                                    this.PROCESS_FRAGMENTED_FRAME(assembler, lease, header);
                                    continue;
                                }

                                this.PROCESS_NORMAL_FRAME(lease);
                            }
                            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                            {
                                if (rented != null)
                                {
                                    BufferLease.ByteArrayPool.Return(rented);
                                }

                                throw;
                            }
                        }

                        if (bufferedCount == 0)
                        {
                            bufferedOffset = 0;
                        }
                        else if (bufferedOffset > 0)
                        {
                            Buffer.BlockCopy(readBuffer, bufferedOffset, readBuffer, 0, bufferedCount);
                            bufferedOffset = 0;
                        }

                        int n = await s.ReceiveAsync(
                            readBuffer.AsMemory(bufferedCount),
                            SocketFlags.None,
                            token).ConfigureAwait(false);
                        if (n == 0)
                        {
                            throw new SocketException((int)SocketError.ConnectionReset);
                        }

                        bufferedCount += n;
                    }
                    catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) && ex is not OperationCanceledException)
                    {
                        _onError(ex, s);
                        break;
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(readBuffer);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            _onError(ex, s);
        }
        finally
        {
            assembler?.Dispose();
        }
    }

    private void PROCESS_FRAGMENTED_FRAME(FragmentAssembler assembler, BufferLease chunkLease, FragmentHeader header)
    {
        try
        {
            ReadOnlySpan<byte> chunkBody = chunkLease.Span[FragmentHeader.WireSize..];
            FragmentAssemblyResult? assembled = assembler.Add(header, chunkBody, out bool streamEvicted);

            if (assembled is not null)
            {
                this.PROCESS_NORMAL_FRAME(assembled.Value.Lease);
            }
        }
        finally
        {
            chunkLease.Dispose();
        }
    }

    private void PROCESS_NORMAL_FRAME(IBufferLease lease)
    {
        IBufferLease original = lease;
        uint? seq = null;
        try
        {
            // SEC-07: Verify signature/decrypt and decompress inbound packet.
            FramePipeline.ProcessInbound(ref lease, _state.Secret.AsSpan(), _options.Algorithm, out seq);

            if (!_sequence.IsValid(seq, s_sequenceOptions.TcpWindow))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Frames.ReplayRejected))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Frames.ReplayRejected, new DiagnosticLog("SDK.TcpFrameReader:Receive", $"replay-rejected transport=tcp seq={seq} current={_sequence.Current()}"));
                }
                if (Codec.DiagnosticsEvents.Source.IsEnabled(Codec.DiagnosticsEvents.Sequence.Rejected))
                {
                    Codec.DiagnosticsEvents.Write(Codec.DiagnosticsEvents.Sequence.Rejected, new
                    {
                        Transport = "TCP",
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
                DiagnosticsEvents.Write(DiagnosticsEvents.Frames.Received, new DiagnosticLog("SDK.TcpFrameReader:Receive", $"received transport=tcp opcode=0x{System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(lease.Span):X4} length={lease.Length} seq={seq}"));
            }

            _onMessage(lease);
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
}
