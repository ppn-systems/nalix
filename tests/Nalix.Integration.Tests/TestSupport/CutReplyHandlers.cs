// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;

namespace Nalix.Integration.Tests.TestSupport;

/// <summary>A handler whose one reply is larger than the socket buffers, so its write blocks until the time limit ends it.</summary>
[PacketHandler("Integration.EndToEnd.CutReply")]
public static class CutReplyHandlers
{
    /// <summary>The characters of the reply's text. It does not compress, and no other packet is made of these bytes only.</summary>
    public const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

    [PacketTimeout(1_000)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(EchoPacket.OpCode)]
    public static async ValueTask ReplyTooLargeAsync(IPacketContext<EchoPacket> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        Random random = new(1);
        EchoPacket reply = new() { Text = new string(random.GetItems<char>(Alphabet, 1_000_000)) };
        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
    }
}
