// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Harness.Contracts.Echo;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Host.Handlers;

/// <summary>
/// Handles plaintext and AEAD-encrypted fixed-size and pooled-buffer echo workloads.
/// </summary>
[PacketHandler("Harness.Echo")]
internal sealed class EchoHandlers
{
    [PacketOpcode(HarnessOpCodes.PingFixed)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketEncryption(false)]
    public static async ValueTask HandlePingFixedAsync(IPacketContext<PingFixed> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        using PacketScope<PingFixedReply> lease = PacketFactory<PingFixedReply>.Acquire();
        lease.Value.Sequence = context.Packet.Sequence;
        lease.Value.TimestampTicks = context.Packet.TimestampTicks;

        await context.Sender.ReplyAsync(lease.Value, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketOpcode(HarnessOpCodes.PingFixedEncrypted)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public static async ValueTask HandlePingFixedEncryptedAsync(IPacketContext<PingFixedEncrypted> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        using PacketScope<PingFixedReply> lease = PacketFactory<PingFixedReply>.Acquire();
        lease.Value.Sequence = context.Packet.Sequence;
        lease.Value.TimestampTicks = context.Packet.TimestampTicks;

        await context.Sender.ReplyAsync(lease.Value, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketOpcode(HarnessOpCodes.EchoPayload)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketEncryption(false)]
    public static async ValueTask HandleEchoPayloadAsync(IPacketContext<EchoPayload> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        using PacketScope<EchoPayloadReply> lease = PacketFactory<EchoPayloadReply>.Acquire();
        lease.Value.Sequence = context.Packet.Sequence;
        if (context.Packet.Data is not null)
        {
            context.Packet.Data.Retain();
            lease.Value.Data = context.Packet.Data;
        }

        await context.Sender.ReplyAsync(lease.Value, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketOpcode(HarnessOpCodes.EchoPayloadEncrypted)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public static async ValueTask HandleEchoPayloadEncryptedAsync(IPacketContext<EchoPayloadEncrypted> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        using PacketScope<EchoPayloadReply> lease = PacketFactory<EchoPayloadReply>.Acquire();
        lease.Value.Sequence = context.Packet.Sequence;
        if (context.Packet.Data is not null)
        {
            context.Packet.Data.Retain();
            lease.Value.Data = context.Packet.Data;
        }

        await context.Sender.ReplyAsync(lease.Value, context.CancellationToken).ConfigureAwait(false);
    }
}
