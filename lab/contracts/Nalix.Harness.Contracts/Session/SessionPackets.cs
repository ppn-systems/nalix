// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Contracts.Session;

/// <summary>
/// Elevates the current encrypted connection to <c>PermissionLevel.USER</c> for stateful workload testing.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class SessionLogin : PacketBase<SessionLogin>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed length of <see cref="ClientName"/>.</summary>
    public const int MaxClientNameLength = 64;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.SessionLogin;

    /// <summary>Gets or sets the client display name.</summary>
    [SerializeOrder(0)]
    public string ClientName { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(this.ClientName) || this.ClientName.Length > MaxClientNameLength)
        {
            failureReason = $"{nameof(this.ClientName)} must be 1..{MaxClientNameLength} non-whitespace characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.ClientName = string.Empty;
    }
}

/// <summary>
/// Response to <see cref="SessionLogin"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class SessionLoginReply : PacketBase<SessionLoginReply>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.SessionLoginReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the connection identifier.</summary>
    [SerializeOrder(1)]
    public ulong ConnectionId { get; set; }

    /// <summary>Gets or sets the granted permission level byte.</summary>
    [SerializeOrder(2)]
    public byte GrantedLevel { get; set; }

    /// <summary>Gets or sets the server Unix timestamp in milliseconds.</summary>
    [SerializeOrder(3)]
    public long ServerUnixMs { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.ConnectionId = 0;
        this.GrantedLevel = 0;
        this.ServerUnixMs = 0;
    }
}

/// <summary>
/// Atomically adds <see cref="Delta"/> to an in-memory counter keyed by <see cref="Key"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class StateMutate : PacketBase<StateMutate>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed length of <see cref="Key"/>.</summary>
    public const int MaxKeyLength = 64;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.StateMutate;

    /// <summary>Gets or sets the state counter key.</summary>
    [SerializeOrder(0)]
    public string Key { get; set; } = string.Empty;

    /// <summary>Gets or sets the delta to add atomically.</summary>
    [SerializeOrder(1)]
    public long Delta { get; set; }

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(this.Key) || this.Key.Length > MaxKeyLength)
        {
            failureReason = $"{nameof(this.Key)} must be 1..{MaxKeyLength} non-whitespace characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Key = string.Empty;
        this.Delta = 0;
    }
}

/// <summary>
/// Response to <see cref="StateMutate"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class StateMutateReply : PacketBase<StateMutateReply>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.StateMutateReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the updated counter value.</summary>
    [SerializeOrder(1)]
    public long CurrentValue { get; set; }

    /// <summary>Gets or sets the cumulative mutation count across all keys.</summary>
    [SerializeOrder(2)]
    public long TotalMutations { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.CurrentValue = 0;
        this.TotalMutations = 0;
    }
}

/// <summary>
/// Queries the current value of an in-memory counter keyed by <see cref="Key"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class StateQuery : PacketBase<StateQuery>, IPacketValidatable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.StateQuery;

    /// <summary>Gets or sets the state counter key.</summary>
    [SerializeOrder(0)]
    public string Key { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(this.Key) || this.Key.Length > StateMutate.MaxKeyLength)
        {
            failureReason = $"{nameof(this.Key)} must be 1..{StateMutate.MaxKeyLength} non-whitespace characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Key = string.Empty;
    }
}

/// <summary>
/// Response to <see cref="StateQuery"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class StateQueryReply : PacketBase<StateQueryReply>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.StateQueryReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the counter value when found.</summary>
    [SerializeOrder(1)]
    public long CurrentValue { get; set; }

    /// <summary>Gets or sets the total number of keys stored on the server.</summary>
    [SerializeOrder(2)]
    public int KeyCount { get; set; }

    /// <summary>Gets or sets the cumulative mutation count across all keys.</summary>
    [SerializeOrder(3)]
    public long TotalMutations { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.CurrentValue = 0;
        this.KeyCount = 0;
        this.TotalMutations = 0;
    }
}
