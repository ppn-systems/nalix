// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;
using System.Collections.Immutable;
using Nalix.Abstractions.Security;
using Nalix.Rbac.Contracts;

namespace Nalix.Rbac.Roles;

/// <summary>
/// Immutable, O(1) effective RBAC security principal attached to an authenticated connection.
/// </summary>
public sealed class RbacPrincipal
{
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _roleLookup;

    internal RbacPrincipal(
        string subjectId,
        string scopeId,
        ulong epoch,
        ulong catalogEpoch,
        PermissionLevel level,
        short priority,
        ImmutableArray<string> roles,
        FrozenSet<string> roleSet,
        ImmutableArray<RoleAssignment> assignments,
        RbacGrantSet grants,
        DateTimeOffset? earliestExpiryUtc)
    {
        this.SubjectId = subjectId;
        this.ScopeId = scopeId;
        this.Epoch = epoch;
        this.CatalogEpoch = catalogEpoch;
        this.Level = level;
        this.Priority = priority;
        this.Roles = roles;
        this.RoleSet = roleSet;
        this.Assignments = assignments;
        this.Grants = grants;
        this.EarliestExpiryUtc = earliestExpiryUtc;
        this.WireRoles = roles.IsDefaultOrEmpty ? string.Empty : string.Join(";", roles);
        _roleLookup = roleSet.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>
    /// Gets the normalized subject identifier (for example user ID, email, or account ID).
    /// </summary>
    public string SubjectId { get; }

    /// <summary>
    /// Gets the optional tenant, organization, or world scope identifier.
    /// </summary>
    public string ScopeId { get; }

    /// <summary>
    /// Gets the monotonic RBAC epoch used to prevent stale concurrent principal updates.
    /// </summary>
    public ulong Epoch { get; }

    /// <summary>
    /// Gets the catalog epoch against which this principal was compiled.
    /// </summary>
    public ulong CatalogEpoch { get; }

    /// <summary>
    /// Gets the effective coarse Nalix transport <see cref="PermissionLevel"/>.
    /// </summary>
    public PermissionLevel Level { get; }

    /// <summary>
    /// Gets the highest authority rank across all active assigned roles.
    /// </summary>
    public short Priority { get; }

    /// <summary>
    /// Gets the sorted active role slugs held by this principal.
    /// </summary>
    public ImmutableArray<string> Roles { get; }

    /// <summary>
    /// Gets the set of active role slugs for O(1) lookup.
    /// </summary>
    public FrozenSet<string> RoleSet { get; }

    /// <summary>
    /// Gets the live role assignments used to compile this principal.
    /// </summary>
    public ImmutableArray<RoleAssignment> Assignments { get; }

    /// <summary>
    /// Gets the compiled effective <see cref="RbacGrantSet"/>.
    /// </summary>
    public RbacGrantSet Grants { get; }

    /// <summary>
    /// Gets the earliest UTC expiration instant among time-boxed role assignments, or <see langword="null"/> if none expire.
    /// </summary>
    public DateTimeOffset? EarliestExpiryUtc { get; }

    /// <summary>
    /// Gets the pre-joined semicolon-separated role list for wire synchronization.
    /// </summary>
    public string WireRoles { get; }

    /// <summary>
    /// Returns <see langword="true"/> when at least one time-boxed assignment has reached its expiration at <paramref name="nowUtc"/>.
    /// </summary>
    /// <param name="nowUtc">The UTC timestamp to check.</param>
    /// <returns><see langword="true"/> if expired; otherwise, <see langword="false"/>.</returns>
    public bool HasExpiredAssignmentAt(DateTimeOffset nowUtc)
        => this.EarliestExpiryUtc is { } exp && nowUtc >= exp;

    /// <summary>
    /// Evaluates whether this principal holds <paramref name="role"/>.
    /// </summary>
    /// <param name="role">The role slug to check.</param>
    /// <returns><see langword="true"/> if held; otherwise, <see langword="false"/>.</returns>
    public bool HasRole(string role)
        => !string.IsNullOrWhiteSpace(role) && this.HasRole(role.AsSpan());

    /// <summary>
    /// Evaluates whether this principal holds <paramref name="role"/> without heap allocation.
    /// </summary>
    /// <param name="role">The role slug span to check.</param>
    /// <returns><see langword="true"/> if held; otherwise, <see langword="false"/>.</returns>
    public bool HasRole(ReadOnlySpan<char> role)
    {
        ReadOnlySpan<char> trimmed = role.Trim();
        return !trimmed.IsEmpty && _roleLookup.Contains(trimmed);
    }

    /// <summary>
    /// Evaluates whether this principal satisfies <paramref name="roles"/> according to <paramref name="match"/>.
    /// </summary>
    /// <param name="roles">The required role slugs.</param>
    /// <param name="match">Whether any role or all roles must match.</param>
    /// <returns><see langword="true"/> if satisfied; otherwise, <see langword="false"/>.</returns>
    public bool MatchesRoles(ReadOnlySpan<string> roles, GrantMatch match = GrantMatch.Any)
    {
        if (roles.IsEmpty)
        {
            return true;
        }

        if (match == GrantMatch.All)
        {
            for (int i = 0; i < roles.Length; i++)
            {
                if (!this.HasRole(roles[i]))
                {
                    return false;
                }
            }

            return true;
        }

        for (int i = 0; i < roles.Length; i++)
        {
            if (this.HasRole(roles[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates whether this principal grants <paramref name="grant"/>.
    /// </summary>
    /// <param name="grant">The permission node to evaluate.</param>
    /// <returns><see langword="true"/> if granted; otherwise, <see langword="false"/>.</returns>
    public bool HasGrant(string grant) => this.Grants.HasGrant(grant);

    /// <summary>
    /// Evaluates whether this principal grants <paramref name="grant"/> without heap allocation.
    /// </summary>
    /// <param name="grant">The permission node span to evaluate.</param>
    /// <returns><see langword="true"/> if granted; otherwise, <see langword="false"/>.</returns>
    public bool HasGrant(ReadOnlySpan<char> grant) => this.Grants.HasGrant(grant);

    /// <summary>
    /// Populates a pooled <see cref="RbacSync"/> packet with this principal's effective state without allocating strings.
    /// </summary>
    /// <param name="packet">The target <see cref="RbacSync"/> packet.</param>
    public void PopulateSyncPacket(RbacSync packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        long expiresAtUnixMs = this.EarliestExpiryUtc is { } exp ? exp.ToUnixTimeMilliseconds() : 0L;
        packet.InitializeSnapshot(
            this.Level,
            this.Priority,
            this.Epoch,
            this.Grants.HasWildcardAll,
            expiresAtUnixMs,
            this.ScopeId,
            this.WireRoles,
            this.Grants.WireGrants,
            this.Grants.WireDenies,
            this.Grants.WireExplicitOnly);
    }
}
