// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Contracts.Control;

/// <summary>
/// Administrative request to inspect or update server INI and access-list configuration.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ServerConfigRequest : PacketBase<ServerConfigRequest>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed length of <see cref="AdminKey"/>.</summary>
    public const int MaxAdminKeyLength = 128;

    /// <summary>Maximum allowed length of <see cref="ServerIniText"/>.</summary>
    public const int MaxIniLength = 81_920;

    /// <summary>Maximum allowed length of <see cref="TrustedProxiesText"/> or <see cref="BlacklistText"/>.</summary>
    public const int MaxListLength = 16_384;

    /// <summary>Maximum allowed length of <see cref="ExpectedHashHex"/>.</summary>
    public const int MaxHashLength = 128;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.ServerConfigRequest;

    /// <summary>Gets or sets the requested configuration operation.</summary>
    [SerializeOrder(0)]
    public ServerConfigOperation Operation { get; set; }

    /// <summary>Gets or sets the administrative secret key.</summary>
    [SerializeOrder(1)]
    public string AdminKey { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether listening port changes are allowed.</summary>
    [SerializeOrder(2)]
    public bool AllowPortChange { get; set; }

    /// <summary>Gets or sets an optional expected config hash for optimistic concurrency checks.</summary>
    [SerializeOrder(3)]
    public string ExpectedHashHex { get; set; } = string.Empty;

    /// <summary>Gets or sets the full <c>server.ini</c> text.</summary>
    [SerializeOrder(4)]
    public string ServerIniText { get; set; } = string.Empty;

    /// <summary>Gets or sets the trusted proxy IP/CIDR list text.</summary>
    [SerializeOrder(5)]
    public string TrustedProxiesText { get; set; } = string.Empty;

    /// <summary>Gets or sets the IP blacklist CIDR list text.</summary>
    [SerializeOrder(6)]
    public string BlacklistText { get; set; } = string.Empty;

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (this.AdminKey is null || this.AdminKey.Length > MaxAdminKeyLength)
        {
            failureReason = $"{nameof(this.AdminKey)} must be non-null and at most {MaxAdminKeyLength} characters.";
            return false;
        }

        if (this.ExpectedHashHex is null || this.ExpectedHashHex.Length > MaxHashLength)
        {
            failureReason = $"{nameof(this.ExpectedHashHex)} must be non-null and at most {MaxHashLength} characters.";
            return false;
        }

        if (this.ServerIniText is null || this.ServerIniText.Length > MaxIniLength)
        {
            failureReason = $"{nameof(this.ServerIniText)} must be non-null and at most {MaxIniLength} characters.";
            return false;
        }

        if (this.TrustedProxiesText is null || this.TrustedProxiesText.Length > MaxListLength)
        {
            failureReason = $"{nameof(this.TrustedProxiesText)} must be non-null and at most {MaxListLength} characters.";
            return false;
        }

        if (this.BlacklistText is null || this.BlacklistText.Length > MaxListLength)
        {
            failureReason = $"{nameof(this.BlacklistText)} must be non-null and at most {MaxListLength} characters.";
            return false;
        }

        if ((this.Operation == ServerConfigOperation.ApplyHotReload || this.Operation == ServerConfigOperation.ApplyAndReloadRuntime)
            && string.IsNullOrWhiteSpace(this.ServerIniText))
        {
            failureReason = $"{nameof(this.ServerIniText)} is required for apply operations.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Operation = ServerConfigOperation.Get;
        this.AdminKey = string.Empty;
        this.AllowPortChange = false;
        this.ExpectedHashHex = string.Empty;
        this.ServerIniText = string.Empty;
        this.TrustedProxiesText = string.Empty;
        this.BlacklistText = string.Empty;
    }
}

/// <summary>
/// Reply carrying active server configuration, validation feedback, and live endpoint state.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ServerConfigReply : PacketBase<ServerConfigReply>, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.ServerConfigReply;

    /// <summary>Gets or sets the operation status.</summary>
    [SerializeOrder(0)]
    public HarnessStatus Status { get; set; }

    /// <summary>Gets or sets the executed configuration operation.</summary>
    [SerializeOrder(1)]
    public ServerConfigOperation Operation { get; set; }

    /// <summary>Gets or sets the in-process runtime reload generation counter.</summary>
    [SerializeOrder(2)]
    public int ReloadGeneration { get; set; }

    /// <summary>Gets or sets the active TCP port.</summary>
    [SerializeOrder(3)]
    public ushort TcpPort { get; set; }

    /// <summary>Gets or sets the active WebSocket port.</summary>
    [SerializeOrder(4)]
    public ushort WebSocketPort { get; set; }

    /// <summary>Gets or sets a value indicating whether TCP Proxy Protocol v2 is enabled.</summary>
    [SerializeOrder(5)]
    public bool TcpProxyProtocolEnabled { get; set; }

    /// <summary>Gets or sets a value indicating whether a <c>.bak</c> rollback snapshot exists on disk.</summary>
    [SerializeOrder(6)]
    public bool HasBackup { get; set; }

    /// <summary>Gets or sets the 16-char SHA-256 hash of the active configuration snapshot.</summary>
    [SerializeOrder(7)]
    public string ConfigHashHex { get; set; } = string.Empty;

    /// <summary>Gets or sets a human-readable result or validation error message.</summary>
    [SerializeOrder(8)]
    public string Message { get; set; } = string.Empty;

    /// <summary>Gets or sets the active <c>server.ini</c> text.</summary>
    [SerializeOrder(9)]
    public string ServerIniText { get; set; } = string.Empty;

    /// <summary>Gets or sets the active trusted proxy CIDR list text.</summary>
    [SerializeOrder(10)]
    public string TrustedProxiesText { get; set; } = string.Empty;

    /// <summary>Gets or sets the active IP blacklist CIDR list text.</summary>
    [SerializeOrder(11)]
    public string BlacklistText { get; set; } = string.Empty;

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Status = HarnessStatus.Ok;
        this.Operation = ServerConfigOperation.Get;
        this.ReloadGeneration = 0;
        this.TcpPort = 0;
        this.WebSocketPort = 0;
        this.TcpProxyProtocolEnabled = false;
        this.HasBackup = false;
        this.ConfigHashHex = string.Empty;
        this.Message = string.Empty;
        this.ServerIniText = string.Empty;
        this.TrustedProxiesText = string.Empty;
        this.BlacklistText = string.Empty;
    }
}
