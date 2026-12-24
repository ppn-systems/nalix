// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;

namespace Nalix.Runtime.Tests.TestSupport;

/// <summary>Handlers with a known outcome each, for the per-handler statistics.</summary>
[PacketHandler]
public sealed class StatisticsController
{
    public const ushort FastOpCode = 0x2201;
    public const ushort SlowOpCode = 0x2202;
    public const ushort ThrowSyncOpCode = 0x2203;
    public const ushort ThrowAsyncOpCode = 0x2204;
    public const ushort TimeoutOpCode = 0x2205;
    public const ushort DeniedOpCode = 0x2206;

    public const int SlowMilliseconds = 50;

    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(FastOpCode)]
    public void Fast(IPacketContext<EchoPacket> context)
    {
    }

    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(SlowOpCode)]
    public async ValueTask Slow(IPacketContext<EchoPacket> context) => await Task.Delay(SlowMilliseconds).ConfigureAwait(false);

    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(ThrowSyncOpCode)]
    public ValueTask ThrowSync(IPacketContext<EchoPacket> context) => throw new InvalidOperationException("sync");

    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(ThrowAsyncOpCode)]
    public async ValueTask ThrowAsync(IPacketContext<EchoPacket> context)
    {
        await Task.Yield();
        throw new InvalidOperationException("async");
    }

    [PacketTimeout(20)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(TimeoutOpCode)]
    public async ValueTask Stuck(IPacketContext<EchoPacket> context)
        => await Task.Delay(Timeout.Infinite, context.CancellationToken).ConfigureAwait(false);

    [PacketPermission(PermissionLevel.SYSTEM_ADMINISTRATOR)]
    [PacketOpcode(DeniedOpCode)]
    public void Restricted(IPacketContext<EchoPacket> context)
    {
    }
}

/// <summary>A controller without an instance.</summary>
[PacketHandler]
public static class StaticStatisticsController
{
    public const ushort OpCode = 0x2207;

    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(OpCode)]
    public static void Run(IPacketContext<EchoPacket> context)
    {
    }
}
