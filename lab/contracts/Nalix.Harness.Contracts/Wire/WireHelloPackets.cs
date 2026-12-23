// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Harness.Contracts.Wire;

/// <summary>
/// Initial wire protocol handshake sent by a client after transport connect.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class WireHello : PacketBase<WireHello>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed length of <see cref="ClientTag"/>.</summary>
    public const int MaxClientTagLength = 64;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.WireHello;

    /// <summary>Gets or sets the client wire protocol version.</summary>
    [SerializeOrder(0)]
    public ushort ProtocolVersion { get; set; }

    /// <summary>Gets or sets an optional client identifier tag.</summary>
    [SerializeOrder(1)]
    public string ClientTag { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (this.ClientTag is null || this.ClientTag.Length > MaxClientTagLength)
        {
            failureReason = $"{nameof(this.ClientTag)} must be non-null and at most {MaxClientTagLength} characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.ProtocolVersion = 0;
        this.ClientTag = string.Empty;
    }
}

/// <summary>
/// Server response to <see cref="WireHello"/>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class WireHelloReply : PacketBase<WireHelloReply>, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.WireHelloReply;

    /// <summary>Gets or sets the negotiation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the server wire protocol version.</summary>
    [SerializeOrder(1)]
    public ushort ServerVersion { get; set; }

    /// <summary>Gets or sets the assigned server connection identifier.</summary>
    [SerializeOrder(2)]
    public ulong ConnectionId { get; set; }

    /// <summary>Gets or sets the server Unix timestamp in milliseconds.</summary>
    [SerializeOrder(3)]
    public long ServerUnixMs { get; set; }

    /// <summary>Gets or sets the client IP address observed by the server.</summary>
    [SerializeOrder(4)]
    public string ObservedClientIp { get; set; } = string.Empty;

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.ServerVersion = 0;
        this.ConnectionId = 0;
        this.ServerUnixMs = 0;
        this.ObservedClientIp = string.Empty;
    }
}
