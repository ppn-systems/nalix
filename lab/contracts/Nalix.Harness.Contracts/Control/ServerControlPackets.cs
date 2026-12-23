// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Contracts.Control;

/// <summary>
/// Administrative control request to inspect status, reload runtime, restart process, or shut down the host.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ServerControlRequest : PacketBase<ServerControlRequest>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed length of <see cref="AdminKey"/>.</summary>
    public const int MaxAdminKeyLength = 128;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.ServerControlRequest;

    /// <summary>Gets or sets the requested control action.</summary>
    [SerializeOrder(0)]
    public ServerControlAction Action { get; set; }

    /// <summary>Gets or sets the administrative secret key.</summary>
    [SerializeOrder(1)]
    public string AdminKey { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (this.AdminKey is null || this.AdminKey.Length > MaxAdminKeyLength)
        {
            failureReason = $"{nameof(this.AdminKey)} must be non-null and at most {MaxAdminKeyLength} characters.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Action = ServerControlAction.Status;
        this.AdminKey = string.Empty;
    }
}

/// <summary>
/// Server status and control acknowledgement reply.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ServerControlReply : PacketBase<ServerControlReply>, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.ServerControlReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the acknowledged action.</summary>
    [SerializeOrder(1)]
    public ServerControlAction Action { get; set; }

    /// <summary>Gets or sets host process uptime in seconds.</summary>
    [SerializeOrder(2)]
    public long UptimeSeconds { get; set; }

    /// <summary>Gets or sets the current active connection count.</summary>
    [SerializeOrder(3)]
    public int ActiveConnections { get; set; }

    /// <summary>Gets or sets the number of keys in the in-memory state store.</summary>
    [SerializeOrder(4)]
    public int StateKeyCount { get; set; }

    /// <summary>Gets or sets the cumulative number of state mutations.</summary>
    [SerializeOrder(5)]
    public long TotalMutations { get; set; }

    /// <summary>Gets or sets the bound TCP port.</summary>
    [SerializeOrder(6)]
    public ushort TcpPort { get; set; }

    /// <summary>Gets or sets the bound WebSocket port.</summary>
    [SerializeOrder(7)]
    public ushort WebSocketPort { get; set; }

    /// <summary>Gets or sets the in-process runtime reload generation counter.</summary>
    [SerializeOrder(8)]
    public int ReloadGeneration { get; set; }

    /// <summary>Gets or sets a human-readable status message.</summary>
    [SerializeOrder(9)]
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether TCP Proxy Protocol v2 is enabled.</summary>
    [SerializeOrder(10)]
    public bool TcpProxyProtocolEnabled { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.Action = ServerControlAction.Status;
        this.UptimeSeconds = 0;
        this.ActiveConnections = 0;
        this.StateKeyCount = 0;
        this.TotalMutations = 0;
        this.TcpPort = 0;
        this.WebSocketPort = 0;
        this.ReloadGeneration = 0;
        this.Message = string.Empty;
        this.TcpProxyProtocolEnabled = false;
    }
}
