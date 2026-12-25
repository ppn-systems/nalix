// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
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
/// The receiving half of one request that is answered in several parts: it takes the frames that carry the sequence id
/// of the request and hands each to every part of its opcode. A refusal by the server and a disconnect end all parts
/// that have not ended yet.
/// </summary>
internal sealed class ReplyReceiver : IDisposable
{
    private readonly ITransportSession _session;
    private readonly ushort _sequenceId;
    private readonly ushort _requestOpCode;
    private readonly ReplyPart[] _parts;

    // Decides whether a part still takes a packet, and whether what it holds is released.
    private readonly Lock _gate = new();

    /// <summary>Starts watching <paramref name="session"/> for the answers to the request.</summary>
    internal ReplyReceiver(ITransportSession session, ushort sequenceId, ushort requestOpCode, ReplyPart[] parts)
    {
        _session = session;
        _sequenceId = sequenceId;
        _requestOpCode = requestOpCode;
        _parts = parts;

        session.OnMessageReceived += this.OnMessageReceived;
        session.OnDisconnected += this.OnDisconnected;
    }

    /// <summary>Stops watching. What has arrived stays with the parts.</summary>
    public void Dispose()
    {
        _session.OnMessageReceived -= this.OnMessageReceived;
        _session.OnDisconnected -= this.OnDisconnected;
    }

    /// <summary>Releases what has arrived and everything that still arrives: the call failed, so nobody gets it.</summary>
    internal void Release()
    {
        lock (_gate)
        {
            foreach (ReplyPart part in _parts)
            {
                part.Release();
            }
        }
    }

    // A frame raised before the unsubscription can still arrive afterwards. All parts have ended by then.
    private void OnMessageReceived(object? sender, [Borrowed] IBufferLease buffer)
    {
        if (buffer.Length < PacketConstants.HeaderSize)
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
            bool open = false;
            bool taken = false;
            foreach (ReplyPart part in _parts)
            {
                if (part.HasEnded)
                {
                    continue;
                }

                open = true;
                if (part.OpCode == header.OpCode)
                {
                    taken = true;
                    IPacket packet = PacketRegistry.Deserialize(buffer.Span);
                    packet.Header = header;
                    part.Take(packet, _gate);
                }
            }

            if (open && !taken && header.OpCode == Directive.StaticOpCode && _sequenceId != 0
                && RequestRefusal.Read(buffer.Span, in header, _requestOpCode, timeoutRefuses: true) is { } refusal)
            {
                this.Fail(refusal);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Subscriptions.HandlerFailed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Subscriptions.HandlerFailed, new DiagnosticLog("SDK.ReplyReceiver:OnMessageReceived", $"handler-failed opcode=0x{header.OpCode:X4}", ex));
            }
        }
    }

    // A dropped session cannot deliver the rest of the reply.
    private void OnDisconnected(object? sender, Exception error)
        => this.Fail(new NetworkException(
            $"Disconnected while waiting for {_parts[0].Name}.",
            error ?? new InvalidOperationException("The transport session was disconnected.")));

    private void Fail(Exception error)
    {
        lock (_gate)
        {
            foreach (ReplyPart part in _parts)
            {
                part.Fail(error);
            }
        }
    }
}
