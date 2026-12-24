// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Rbac.Contracts;

/// <summary>
/// Represents a packet used to query or push an authenticated connection's effective RBAC roles and permissions.
/// </summary>
[Packet]
[ExcludeFromCodeCoverage]
[GenerateFormatterAttribute]
[SerializePackable(SerializeLayout.Explicit)]
[DebuggerDisplay("RBAC_SYNC Stage={Stage}, Level={Level}, Epoch={Epoch}, Reason={Reason}")]
public sealed partial class RbacSync : PacketBase<RbacSync>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>
    /// Maximum allowed length for <see cref="ScopeId"/>.
    /// </summary>
    public const int MaxScopeIdLength = 256;

    /// <summary>
    /// Maximum allowed length for serialized role, grant, deny, and explicit-only lists.
    /// </summary>
    public const int MaxFieldLength = 16384;

    /// <inheritdoc/>
    public static ushort StaticOpCode => (ushort)ProtocolOpCode.RBAC_SYNC;

    /// <summary>
    /// Gets or sets the RBAC sync lifecycle stage.
    /// </summary>
    [SerializeOrder(0)]
    public RbacSyncStage Stage { get; set; }

    /// <summary>
    /// Gets or sets the protocol reason returned by the server.
    /// </summary>
    [SerializeOrder(1)]
    public ProtocolReason Reason { get; set; }

    /// <summary>
    /// Gets or sets the effective coarse transport <see cref="PermissionLevel"/>.
    /// </summary>
    [SerializeOrder(2)]
    public PermissionLevel Level { get; set; }

    /// <summary>
    /// Gets or sets the highest authority priority among the subject's active roles.
    /// </summary>
    [SerializeOrder(3)]
    public short RolePriority { get; set; }

    /// <summary>
    /// Gets or sets the monotonic RBAC principal epoch assigned by the server.
    /// </summary>
    [SerializeOrder(4)]
    public ulong Epoch { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the <c>*</c> wildcard grant is active.
    /// </summary>
    [SerializeOrder(5)]
    public bool HasWildcardAll { get; set; }

    /// <summary>
    /// Gets or sets the earliest UTC expiration timestamp in Unix milliseconds among time-boxed roles, or <c>0</c> if none expire.
    /// </summary>
    [SerializeOrder(6)]
    public long ExpiresAtUnixMs { get; set; }

    /// <summary>
    /// Gets or sets the optional tenant/organization/world scope identifier.
    /// </summary>
    [SerializeOrder(7)]
    public string ScopeId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the semicolon-separated active role slugs.
    /// </summary>
    [SerializeOrder(8)]
    public string Roles { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the semicolon-separated positive grants.
    /// </summary>
    [SerializeOrder(9)]
    public string Grants { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the semicolon-separated explicit deny rules.
    /// </summary>
    [SerializeOrder(10)]
    public string Denies { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the semicolon-separated explicit-only rules withheld from wildcards.
    /// </summary>
    [SerializeOrder(11)]
    public string ExplicitOnly { get; set; } = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="RbacSync"/> class.
    /// </summary>
    public RbacSync() => this.ResetForPool();

    /// <summary>
    /// Initializes the packet as a client query requesting the current RBAC snapshot.
    /// </summary>
    public void InitializeQuery()
    {
        this.Priority = PacketPriority.HIGH;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = RbacSyncStage.QUERY;
        this.Reason = ProtocolReason.NONE;
        this.Level = PermissionLevel.NONE;
        this.RolePriority = 0;
        this.Epoch = 0;
        this.HasWildcardAll = false;
        this.ExpiresAtUnixMs = 0;
        this.ScopeId = string.Empty;
        this.Roles = string.Empty;
        this.Grants = string.Empty;
        this.Denies = string.Empty;
        this.ExplicitOnly = string.Empty;
    }

    /// <summary>
    /// Initializes the packet as a server snapshot containing effective roles and permissions.
    /// </summary>
    /// <param name="level">Effective transport permission level.</param>
    /// <param name="priority">Highest role priority.</param>
    /// <param name="epoch">Monotonic principal epoch.</param>
    /// <param name="hasWildcardAll">Whether the <c>*</c> wildcard grant is active.</param>
    /// <param name="expiresAtUnixMs">Earliest role expiry in Unix milliseconds, or <c>0</c>.</param>
    /// <param name="scopeId">Optional scope identifier.</param>
    /// <param name="roles">Semicolon-separated role slugs.</param>
    /// <param name="grants">Semicolon-separated positive grants.</param>
    /// <param name="denies">Semicolon-separated deny rules.</param>
    /// <param name="explicitOnly">Semicolon-separated explicit-only rules.</param>
    public void InitializeSnapshot(
        PermissionLevel level,
        short priority,
        ulong epoch,
        bool hasWildcardAll,
        long expiresAtUnixMs,
        string scopeId,
        string roles,
        string grants,
        string denies,
        string explicitOnly)
    {
        ArgumentNullException.ThrowIfNull(scopeId);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(denies);
        ArgumentNullException.ThrowIfNull(explicitOnly);

        this.Priority = PacketPriority.HIGH;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = RbacSyncStage.SNAPSHOT;
        this.Reason = ProtocolReason.NONE;
        this.Level = level;
        this.RolePriority = priority;
        this.Epoch = epoch;
        this.HasWildcardAll = hasWildcardAll;
        this.ExpiresAtUnixMs = expiresAtUnixMs;
        this.ScopeId = scopeId;
        this.Roles = roles;
        this.Grants = grants;
        this.Denies = denies;
        this.ExplicitOnly = explicitOnly;
    }

    /// <summary>
    /// Initializes the packet as a failed RBAC sync snapshot.
    /// </summary>
    /// <param name="reason">The protocol reason describing why sync failed.</param>
    public void InitializeFailure(ProtocolReason reason)
    {
        this.Priority = PacketPriority.HIGH;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = RbacSyncStage.SNAPSHOT;
        this.Reason = reason == ProtocolReason.NONE ? ProtocolReason.UNAUTHORIZED : reason;
        this.Level = PermissionLevel.NONE;
        this.RolePriority = 0;
        this.Epoch = 0;
        this.HasWildcardAll = false;
        this.ExpiresAtUnixMs = 0;
        this.ScopeId = string.Empty;
        this.Roles = string.Empty;
        this.Grants = string.Empty;
        this.Denies = string.Empty;
        this.ExplicitOnly = string.Empty;
    }

    /// <summary>
    /// Reconstructs an <see cref="RbacGrantSet"/> from the snapshot fields on this packet.
    /// </summary>
    /// <returns>An immutable <see cref="RbacGrantSet"/>.</returns>
    public RbacGrantSet ToGrantSet()
        => RbacGrantSet.FromWire(this.Grants, this.Denies, this.ExplicitOnly, this.HasWildcardAll);

    /// <summary>
    /// Parses the semicolon-separated <see cref="Roles"/> field into an array of role slugs.
    /// </summary>
    /// <returns>An array of active role slugs.</returns>
    public string[] GetRoles()
        => string.IsNullOrWhiteSpace(this.Roles)
            ? []
            : this.Roles.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <inheritdoc/>
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (!Enum.IsDefined(this.Stage) || this.Stage == RbacSyncStage.NONE)
        {
            failureReason = "RbacSync.Stage must be QUERY or SNAPSHOT.";
            return false;
        }

        if (!Enum.IsDefined(this.Reason) || !Enum.IsDefined(this.Level))
        {
            failureReason = "RbacSync contains an undefined Reason or Level.";
            return false;
        }

        if (this.ScopeId.Length > MaxScopeIdLength ||
            this.Roles.Length > MaxFieldLength ||
            this.Grants.Length > MaxFieldLength ||
            this.Denies.Length > MaxFieldLength ||
            this.ExplicitOnly.Length > MaxFieldLength)
        {
            failureReason = "RbacSync field length exceeds maximum allowed limit.";
            return false;
        }

        if (this.Stage == RbacSyncStage.QUERY)
        {
            if (this.Reason != ProtocolReason.NONE ||
                this.Level != PermissionLevel.NONE ||
                this.RolePriority != 0 ||
                this.Epoch != 0 ||
                this.HasWildcardAll ||
                this.ExpiresAtUnixMs != 0 ||
                this.ScopeId.Length > 0 ||
                this.Roles.Length > 0 ||
                this.Grants.Length > 0 ||
                this.Denies.Length > 0 ||
                this.ExplicitOnly.Length > 0)
            {
                failureReason = "RbacSync.QUERY must not carry snapshot payload fields.";
                return false;
            }

            failureReason = null;
            return true;
        }

        if (this.ExpiresAtUnixMs < 0)
        {
            failureReason = "RbacSync.ExpiresAtUnixMs cannot be negative.";
            return false;
        }

        if (this.Reason == ProtocolReason.NONE)
        {
            if (this.Level == PermissionLevel.NONE || this.Epoch == 0)
            {
                failureReason = "Successful RbacSync.SNAPSHOT requires non-NONE Level and non-zero Epoch.";
                return false;
            }
        }
        else if (this.Level != PermissionLevel.NONE ||
                 this.RolePriority != 0 ||
                 this.Epoch != 0 ||
                 this.HasWildcardAll ||
                 this.ExpiresAtUnixMs != 0)
        {
            failureReason = "Failed RbacSync.SNAPSHOT must not carry active authority fields.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <summary>
    /// Resets the packet to its pooled default state.
    /// </summary>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.Stage = RbacSyncStage.NONE;
        this.Reason = ProtocolReason.NONE;
        this.Level = PermissionLevel.NONE;
        this.RolePriority = 0;
        this.Epoch = 0;
        this.HasWildcardAll = false;
        this.ExpiresAtUnixMs = 0;
        this.ScopeId = string.Empty;
        this.Roles = string.Empty;
        this.Grants = string.Empty;
        this.Denies = string.Empty;
        this.ExplicitOnly = string.Empty;
    }
}
