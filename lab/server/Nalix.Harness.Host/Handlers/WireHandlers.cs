// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Host.Handlers;

/// <summary>
/// Handles initial <see cref="WireHello"/> protocol version negotiation.
/// </summary>
[PacketHandler("Harness.Wire")]
internal sealed class WireHandlers
{
    [PacketOpcode(HarnessOpCodes.WireHello)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketEncryption(false)]
    public static async ValueTask HandleHelloAsync(IPacketContext<WireHello> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        ushort clientVersion = context.Packet.ProtocolVersion;
        ulong connectionId = context.Connection.ConnectionId;

        using PacketScope<WireHelloReply> lease = PacketFactory<WireHelloReply>.Acquire();
        WireHelloReply reply = lease.Value;
        reply.Status = clientVersion == WireProtocol.Version
            ? HarnessStatus.Ok
            : HarnessStatus.VersionMismatch;
        reply.ServerVersion = WireProtocol.Version;
        reply.ConnectionId = connectionId;
        reply.ServerUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        reply.ObservedClientIp = context.Connection.NetworkEndpoint?.Address ?? string.Empty;

        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
    }
}
