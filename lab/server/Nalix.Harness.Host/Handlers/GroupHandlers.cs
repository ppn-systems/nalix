// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Harness.Contracts.Groups;
using Nalix.Harness.Contracts.Wire;
using Nalix.Network.Connections;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Groups;

namespace Nalix.Harness.Host.Handlers;

/// <summary>
/// Handles group membership and multicast fan-out workloads.
/// </summary>
[PacketHandler("Harness.Groups")]
internal sealed class GroupHandlers
{
    private readonly ConnectionHub _hub;
    private readonly InMemoryGroupStore _groups;

    public GroupHandlers(ConnectionHub hub, InMemoryGroupStore groups)
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _groups = groups ?? throw new ArgumentNullException(nameof(groups));
    }

    [PacketOpcode(HarnessOpCodes.GroupJoin)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public async ValueTask HandleJoinAsync(IPacketContext<GroupJoin> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string groupName = context.Packet.GroupName;
        await _groups.AddToGroupAsync(groupName, context.Connection, context.CancellationToken).ConfigureAwait(false);
        int memberCount = _groups.GetGroupMembers(groupName).Count;

        using PacketScope<GroupJoinReply> lease = PacketFactory<GroupJoinReply>.Acquire();
        lease.Value.Status = HarnessStatus.Ok;
        lease.Value.MemberCount = memberCount;

        await context.Sender.ReplyAsync(lease.Value, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketOpcode(HarnessOpCodes.GroupLeave)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public async ValueTask HandleLeaveAsync(IPacketContext<GroupLeave> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string groupName = context.Packet.GroupName;
        await _groups.RemoveFromGroupAsync(groupName, context.Connection, context.CancellationToken).ConfigureAwait(false);
        int memberCount = _groups.GetGroupMembers(groupName).Count;

        using PacketScope<GroupLeaveReply> lease = PacketFactory<GroupLeaveReply>.Acquire();
        lease.Value.Status = HarnessStatus.Ok;
        lease.Value.MemberCount = memberCount;

        await context.Sender.ReplyAsync(lease.Value, context.CancellationToken).ConfigureAwait(false);
    }

    [PacketOpcode(HarnessOpCodes.GroupBroadcast)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public async ValueTask HandleBroadcastAsync(IPacketContext<GroupBroadcast> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        string groupName = context.Packet.GroupName;
        ulong sequence = context.Packet.Sequence;
        long sentAtTicks = context.Packet.SentAtTicks;
        string message = context.Packet.Message;
        ulong senderId = context.Connection.ConnectionId;

        int recipientCount = _groups.GetGroupMembers(groupName).Count;
        if (recipientCount > 0)
        {
            using PacketScope<GroupMessageEvent> evtLease = PacketFactory<GroupMessageEvent>.Acquire();
            GroupMessageEvent evt = evtLease.Value;
            evt.GroupName = groupName;
            evt.SenderConnectionId = senderId;
            evt.Sequence = sequence;
            evt.SentAtTicks = sentAtTicks;
            evt.Message = message;

            await _hub.MulticastAsync(_groups, groupName, evt, enableEncrypt: true, context.CancellationToken)
                .ConfigureAwait(false);
        }

        using PacketScope<GroupBroadcastReply> replyLease = PacketFactory<GroupBroadcastReply>.Acquire();
        replyLease.Value.Status = HarnessStatus.Ok;
        replyLease.Value.RecipientCount = recipientCount;

        await context.Sender.ReplyAsync(replyLease.Value, context.CancellationToken).ConfigureAwait(false);
    }
}
