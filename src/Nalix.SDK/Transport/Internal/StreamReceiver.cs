// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Channels;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Extensions;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// The receiving half of one stream: it takes the frames that carry the sequence id of the request and puts the chunks
/// into <see cref="Reader"/>. The reader ends after the last chunk, and fails when the server refuses the request or
/// the session disconnects, in each case after the chunks that arrived before.
/// </summary>
/// <typeparam name="TResponse">The type of the chunks.</typeparam>
internal sealed class StreamReceiver<TResponse> : IDisposable
    where TResponse : class, IPacket, IPacketStaticOpcode, IPacketStreamable
{
    private readonly ITransportSession _session;
    private readonly ushort _sequenceId;
    private readonly ushort _requestOpCode;
    private readonly EventHandler<IBufferLease> _onMessage;
    private readonly EventHandler<Exception> _onDisconnected;

    // Unbounded, so that the thread reading from the network never blocks: a slow consumer grows the memory, as is
    // usual for a download. More than one thread may write (that depends on the transport), one reads.
    private readonly Channel<TResponse> _channel =
        Channel.CreateUnbounded<TResponse>(new UnboundedChannelOptions { SingleReader = true });

    private int _disposed;

    /// <summary>Starts watching <paramref name="session"/> for the answers to the request.</summary>
    internal StreamReceiver(ITransportSession session, ushort sequenceId, ushort requestOpCode)
    {
        _session = session;
        _sequenceId = sequenceId;
        _requestOpCode = requestOpCode;
        _onMessage = this.OnMessageReceived;
        _onDisconnected = this.OnDisconnected;

        session.OnMessageReceived += _onMessage;
        session.OnDisconnected += _onDisconnected;
    }

    /// <summary>Gets the chunks of the stream.</summary>
    internal ChannelReader<TResponse> Reader => _channel.Reader;

    /// <summary>Stops watching and returns the chunks nobody read to the pool.</summary>
    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        _session.OnMessageReceived -= _onMessage;
        _session.OnDisconnected -= _onDisconnected;
        _ = _channel.Writer.TryComplete();

        while (_channel.Reader.TryRead(out TResponse? leftover))
        {
            DisposePacket(leftover);
        }
    }

    private void OnMessageReceived(object? sender, [Borrowed] IBufferLease buffer)
    {
        // A frame raised before the unsubscription can still arrive afterwards (queued on the session's Dispatcher,
        // or raised from a handler snapshot on another thread). The session owns the lease; never dispose it here.
        if (Volatile.Read(ref _disposed) != 0 || buffer.Length < PacketConstants.HeaderSize)
        {
            return;
        }

        // The header first: a frame of another exchange is not deserialized, whatever its type.
        ref readonly PacketHeader header = ref buffer.Span.AsHeaderRef();
        if (header.SequenceId != _sequenceId)
        {
            return;
        }

        try
        {
            if (header.OpCode == TResponse.StaticOpCode)
            {
                this.Accept(buffer, in header);
            }
            else if (header.OpCode == Directive.StaticOpCode && _sequenceId != 0
                && RequestRefusal.Read(buffer.Span, in header, _requestOpCode, timeoutRefuses: true) is { } refusal)
            {
                _ = _channel.Writer.TryComplete(refusal);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Subscriptions.HandlerFailed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Subscriptions.HandlerFailed, new DiagnosticLog("SDK.StreamReceiver:OnMessageReceived", $"handler-failed type={typeof(TResponse).Name}", ex));
            }
        }
    }

    private void Accept([Borrowed] IBufferLease buffer, ref readonly PacketHeader header)
    {
        IPacket packet = PacketRegistry.Deserialize(buffer.Span);
        packet.Header = header;

        if (packet is not TResponse chunk)
        {
            DisposePacket(packet);
            return;
        }

        // Read the end flag before the chunk is handed off: once it is in the channel the caller owns it and may
        // already have disposed it (resetting the flag) by the time this thread looks again.
        bool endOfStream = chunk.IsEndOfStream;

        if (!_channel.Writer.TryWrite(chunk))
        {
            DisposePacket(chunk);
            return;
        }

        if (endOfStream)
        {
            _ = _channel.Writer.TryComplete();
        }
    }

    private void OnDisconnected(object? sender, Exception error)
        => _channel.Writer.TryComplete(error ?? new NetworkException("Client disconnected unexpectedly during stream."));

    private static void DisposePacket(IPacket packet)
    {
        if (packet is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
