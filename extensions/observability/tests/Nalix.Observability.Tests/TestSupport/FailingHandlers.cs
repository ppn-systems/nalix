// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>A handler that fails every request with an exception that names an address.</summary>
[PacketHandler("Observability.Failing")]
public static class FailingHandlers
{
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(FailingPacket.OpCode)]
    public static void Handle(IPacketContext<FailingPacket> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        throw new InvalidOperationException($"lost the peer 203.0.113.7:5000 on request {context.Packet.Sequence}");
    }
}
