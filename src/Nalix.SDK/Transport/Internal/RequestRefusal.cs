// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;

namespace Nalix.SDK.Transport.Internal;

/// <summary>Reads the directive with which the server refuses a request.</summary>
internal static class RequestRefusal
{
    /// <summary>
    /// Reads a <c>Directive</c> frame that carries the sequence id of a request; matching the sequence id is the
    /// caller's part.
    /// </summary>
    /// <param name="frame">The whole frame.</param>
    /// <param name="header">The header of <paramref name="frame"/>.</param>
    /// <param name="requestOpCode">The opcode of the request; 0 when it is not known.</param>
    /// <param name="timeoutRefuses">
    /// Whether a <c>TIMEOUT</c> directive refuses the request too. It names no opcode: its <c>Arg0</c> is the time limit
    /// of the handler.
    /// </param>
    /// <returns>
    /// The refusal, or <see langword="null"/> when the directive is of another type or names another opcode.
    /// </returns>
    /// <remarks>A frame that cannot be deserialized throws; the caller reports it.</remarks>
    internal static RequestRejectedException? Read(
        ReadOnlySpan<byte> frame, ref readonly PacketHeader header, ushort requestOpCode, bool timeoutRefuses = false)
    {
        IPacket packet = PacketRegistry.Deserialize(frame);
        try
        {
            if (packet is not Directive directive)
            {
                return null;
            }

            ushort opCode = 0;
            if (directive.Type == ControlType.FAIL)
            {
                // Arg0 is the denied request's opcode when the sender knows it; 0 means "not stated".
                if (directive.Arg0 > ushort.MaxValue || (directive.Arg0 != 0 && requestOpCode != 0 && directive.Arg0 != requestOpCode))
                {
                    return null;
                }

                opCode = (ushort)directive.Arg0;
            }
            else if (!timeoutRefuses || directive.Type != ControlType.TIMEOUT)
            {
                return null;
            }

            return new RequestRejectedException(
                directive.Reason, directive.Action, opCode, header.SequenceId,
                directive.Arg1 == 0 ? null : TimeSpan.FromMilliseconds(directive.Arg1),
                directive.Arg2);
        }
        finally
        {
            if (packet is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
