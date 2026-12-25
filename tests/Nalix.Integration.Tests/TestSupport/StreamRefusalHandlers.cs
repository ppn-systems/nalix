// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;

namespace Nalix.Integration.Tests.TestSupport;

/// <summary>Stream handlers that the server refuses, each in another way.</summary>
[PacketHandler("Integration.EndToEnd.StreamRefusal")]
public static class StreamRefusalHandlers
{
    [PacketPermission(PermissionLevel.SYSTEM_ADMINISTRATOR)]
    [PacketOpcode(ForbiddenStreamRequest.OpCode)]
    public static async IAsyncEnumerable<RefusalStreamItem> StreamForbiddenAsync(IPacketContext<ForbiddenStreamRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await Task.Yield();
        yield return Item(0);
    }

    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(FaultingStreamRequest.OpCode)]
    public static async IAsyncEnumerable<RefusalStreamItem> StreamFaultingAsync(IPacketContext<FaultingStreamRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        int items = context.Packet.Items;

        await Task.Yield();
        for (int i = 0; i < items; i++)
        {
            yield return Item(i);
        }

        throw new InvalidOperationException("The stream handler failed on purpose.");
    }

    [PacketTimeout(300)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(SlowStreamRequest.OpCode)]
    public static async IAsyncEnumerable<RefusalStreamItem> StreamSlowAsync(IPacketContext<SlowStreamRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        yield return Item(0);
        await Task.Delay(Timeout.Infinite, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketRateLimit(1)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(LimitedStreamRequest.OpCode)]
    public static async IAsyncEnumerable<RefusalStreamItem> StreamLimitedAsync(IPacketContext<LimitedStreamRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        await Task.Yield();
        yield return Item(0);
    }

    private static RefusalStreamItem Item(int index)
    {
        RefusalStreamItem item = RefusalStreamItem.Create();
        item.Index = index;
        return item;
    }
}
