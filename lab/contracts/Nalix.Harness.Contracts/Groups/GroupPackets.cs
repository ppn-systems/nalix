// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Contracts.Groups;

/// <summary>
/// Joins a named broadcast group for fan-out benchmarking.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GroupJoin : PacketBase<GroupJoin>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed length of <see cref="GroupName"/>.</summary>
    public const int MaxGroupNameLength = 64;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.GroupJoin;

    /// <summary>Gets or sets the group name.</summary>
    [SerializeOrder(0)]
    public string GroupName { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(this.GroupName) || this.GroupName.Length > MaxGroupNameLength)
        {
            failureReason = $"{nameof(this.GroupName)} must be 1..{MaxGroupNameLength} non-whitespace characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.GroupName = string.Empty;
    }
}

/// <summary>
/// Response to <see cref="GroupJoin"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GroupJoinReply : PacketBase<GroupJoinReply>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.GroupJoinReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the current number of members in the group.</summary>
    [SerializeOrder(1)]
    public int MemberCount { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.MemberCount = 0;
    }
}

/// <summary>
/// Leaves a named broadcast group.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GroupLeave : PacketBase<GroupLeave>, IPacketValidatable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.GroupLeave;

    /// <summary>Gets or sets the group name.</summary>
    [SerializeOrder(0)]
    public string GroupName { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(this.GroupName) || this.GroupName.Length > GroupJoin.MaxGroupNameLength)
        {
            failureReason = $"{nameof(this.GroupName)} must be 1..{GroupJoin.MaxGroupNameLength} non-whitespace characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.GroupName = string.Empty;
    }
}

/// <summary>
/// Response to <see cref="GroupLeave"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GroupLeaveReply : PacketBase<GroupLeaveReply>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.GroupLeaveReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the remaining number of members in the group.</summary>
    [SerializeOrder(1)]
    public int MemberCount { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.MemberCount = 0;
    }
}

/// <summary>
/// Broadcasts a message to all connections currently in <see cref="GroupName"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GroupBroadcast : PacketBase<GroupBroadcast>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed length of <see cref="Message"/>.</summary>
    public const int MaxMessageLength = 512;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.GroupBroadcast;

    /// <summary>Gets or sets the target group name.</summary>
    [SerializeOrder(0)]
    public string GroupName { get; set; } = string.Empty;

    /// <summary>Gets or sets the sender-assigned sequence number.</summary>
    [SerializeOrder(1)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the sender stopwatch timestamp ticks.</summary>
    [SerializeOrder(2)]
    public long SentAtTicks { get; set; }

    /// <summary>Gets or sets the message payload text.</summary>
    [SerializeOrder(3)]
    public string Message { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(this.GroupName) || this.GroupName.Length > GroupJoin.MaxGroupNameLength)
        {
            failureReason = $"{nameof(this.GroupName)} must be 1..{GroupJoin.MaxGroupNameLength} non-whitespace characters.";
            return false;
        }

        if (this.Message is null || this.Message.Length > MaxMessageLength)
        {
            failureReason = $"{nameof(this.Message)} must be non-null and at most {MaxMessageLength} characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.GroupName = string.Empty;
        this.Sequence = 0;
        this.SentAtTicks = 0;
        this.Message = string.Empty;
    }
}

/// <summary>
/// Response to <see cref="GroupBroadcast"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GroupBroadcastReply : PacketBase<GroupBroadcastReply>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.GroupBroadcastReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the number of group members targeted by the multicast.</summary>
    [SerializeOrder(1)]
    public int RecipientCount { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.RecipientCount = 0;
    }
}

/// <summary>
/// Unsolicited server push delivered to every connection in <see cref="GroupName"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GroupMessageEvent : PacketBase<GroupMessageEvent>, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.GroupMessageEvent;

    /// <summary>Gets or sets the group name.</summary>
    [SerializeOrder(0)]
    public string GroupName { get; set; } = string.Empty;

    /// <summary>Gets or sets the originating server connection identifier.</summary>
    [SerializeOrder(1)]
    public ulong SenderConnectionId { get; set; }

    /// <summary>Gets or sets the sender-assigned sequence number.</summary>
    [SerializeOrder(2)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the sender stopwatch timestamp ticks.</summary>
    [SerializeOrder(3)]
    public long SentAtTicks { get; set; }

    /// <summary>Gets or sets the message payload text.</summary>
    [SerializeOrder(4)]
    public string Message { get; set; } = string.Empty;

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.GroupName = string.Empty;
        this.SenderConnectionId = 0;
        this.Sequence = 0;
        this.SentAtTicks = 0;
        this.Message = string.Empty;
    }
}
