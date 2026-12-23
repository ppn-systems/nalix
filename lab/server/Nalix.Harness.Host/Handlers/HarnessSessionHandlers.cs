// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Harness.Contracts.Session;
using Nalix.Harness.Contracts.Wire;
using Nalix.Harness.Host.Domain;

namespace Nalix.Harness.Host.Handlers;

/// <summary>
/// Handles stateful session elevation and in-memory state mutations through the full middleware pipeline.
/// </summary>
[PacketHandler("Harness.Session")]
internal sealed class HarnessSessionHandlers
{
    private readonly HarnessStateStore _stateStore;

    public HarnessSessionHandlers(HarnessStateStore stateStore)
        => _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));

    [PacketOpcode(HarnessOpCodes.SessionLogin)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public static async ValueTask HandleLoginAsync(IPacketContext<SessionLogin> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Connection.Level = PermissionLevel.USER;

        using PacketScope<SessionLoginReply> lease = PacketFactory<SessionLoginReply>.Acquire();
        SessionLoginReply reply = lease.Value;
        reply.Status = HarnessStatus.Ok;
        reply.ConnectionId = context.Connection.ConnectionId;
        reply.GrantedLevel = (byte)PermissionLevel.USER;
        reply.ServerUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketOpcode(HarnessOpCodes.StateMutate)]
    [PacketPermission(PermissionLevel.USER)]
    [PacketEncryption(true)]
    [PacketRateLimit(100_000, 100_000)]
    [PacketTimeout(5_000)]
    public async ValueTask HandleMutateAsync(IPacketContext<StateMutate> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string key = context.Packet.Key;
        long delta = context.Packet.Delta;

        bool updated = _stateStore.TryMutate(key, delta, out long currentValue, out long totalMutations);

        using PacketScope<StateMutateReply> lease = PacketFactory<StateMutateReply>.Acquire();
        StateMutateReply reply = lease.Value;
        reply.Status = updated ? HarnessStatus.Ok : HarnessStatus.CapacityExceeded;
        reply.CurrentValue = currentValue;
        reply.TotalMutations = totalMutations;

        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketOpcode(HarnessOpCodes.StateQuery)]
    [PacketPermission(PermissionLevel.USER)]
    [PacketEncryption(true)]
    [PacketTimeout(5_000)]
    public async ValueTask HandleQueryAsync(IPacketContext<StateQuery> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string key = context.Packet.Key;
        bool found = _stateStore.TryQuery(key, out long currentValue);

        using PacketScope<StateQueryReply> lease = PacketFactory<StateQueryReply>.Acquire();
        StateQueryReply reply = lease.Value;
        reply.Status = found ? HarnessStatus.Ok : HarnessStatus.NotFound;
        reply.CurrentValue = currentValue;
        reply.KeyCount = _stateStore.KeyCount;
        reply.TotalMutations = _stateStore.TotalMutations;

        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
    }
}
