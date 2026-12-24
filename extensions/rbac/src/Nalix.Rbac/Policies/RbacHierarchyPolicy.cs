// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Policies;

/// <summary>
/// Pure RBAC anti-escalation, strict-priority authority, and role-assignment policy helpers.
/// </summary>
public static class RbacHierarchyPolicy
{
    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="caller"/> holds unrestricted standing owner authority
    /// (priority at least <paramref name="ownerPriority"/>, the <c>*</c> wildcard grant, and no explicit denies).
    /// </summary>
    /// <param name="caller">The calling principal.</param>
    /// <param name="ownerPriority">The minimum priority treated as standing owner (defaults to 255).</param>
    /// <returns><see langword="true"/> if standing owner; otherwise, <see langword="false"/>.</returns>
    public static bool IsStandingOwner(RbacPrincipal caller, short ownerPriority = 255)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return caller.Priority >= ownerPriority &&
               caller.Grants.HasWildcardAll &&
               !caller.Grants.DenyAll &&
               caller.Grants.ExactDenies.Count == 0 &&
               caller.Grants.DeniedPrefixes.Length == 0;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="caller"/> strictly outranks <paramref name="targetPriority"/>
    /// or holds standing owner authority.
    /// </summary>
    /// <param name="caller">The calling principal.</param>
    /// <param name="targetPriority">The target role or principal priority.</param>
    /// <param name="ownerPriority">The standing owner priority threshold.</param>
    /// <returns><see langword="true"/> if authorized; otherwise, <see langword="false"/>.</returns>
    public static bool HasStrictPriorityAuthority(RbacPrincipal caller, short targetPriority, short ownerPriority = 255)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return IsStandingOwner(caller, ownerPriority) || targetPriority < caller.Priority;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="caller"/> holds every permission granted by <paramref name="targetRole"/>,
    /// preventing lateral privilege escalation.
    /// </summary>
    /// <param name="caller">The calling principal.</param>
    /// <param name="targetRole">The target compiled role.</param>
    /// <param name="knownGrants">Optional full catalog of known permission nodes used to expand wildcard prefixes.</param>
    /// <returns><see langword="true"/> if the caller holds all grants of <paramref name="targetRole"/>; otherwise, <see langword="false"/>.</returns>
    public static bool CallerHoldsAllRoleGrants(
        RbacPrincipal caller,
        CompiledRole targetRole,
        ReadOnlySpan<string> knownGrants = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(targetRole);

        return CALLER_COVERS_GRANT_SET(caller.Grants, targetRole.Grants, knownGrants);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="caller"/> can assign or revoke <paramref name="targetRole"/>
    /// (both strictly higher priority and holding all permissions in <paramref name="targetRole"/>).
    /// </summary>
    /// <param name="caller">The calling principal.</param>
    /// <param name="targetRole">The target role to assign or revoke.</param>
    /// <param name="knownGrants">Optional known grant universe for wildcard expansion checks.</param>
    /// <param name="ownerPriority">The standing owner priority threshold.</param>
    /// <returns><see langword="true"/> if assignment is permitted; otherwise, <see langword="false"/>.</returns>
    public static bool CanAssignRole(
        RbacPrincipal caller,
        CompiledRole targetRole,
        ReadOnlySpan<string> knownGrants = default,
        short ownerPriority = 255)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(targetRole);

        if (IsStandingOwner(caller, ownerPriority))
        {
            return true;
        }

        return HasStrictPriorityAuthority(caller, targetRole.Priority, ownerPriority) &&
               CallerHoldsAllRoleGrants(caller, targetRole, knownGrants);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="caller"/> strictly outranks <paramref name="target"/>
    /// and holds every effective exact/wildcard grant of <paramref name="target"/>.
    /// </summary>
    /// <param name="caller">The calling principal.</param>
    /// <param name="target">The target principal.</param>
    /// <param name="knownGrants">Optional known grant universe for wildcard expansion checks.</param>
    /// <param name="ownerPriority">The standing owner priority threshold.</param>
    /// <returns><see langword="true"/> if <paramref name="caller"/> may manage <paramref name="target"/>.</returns>
    public static bool CanManageTarget(
        RbacPrincipal caller,
        RbacPrincipal target,
        ReadOnlySpan<string> knownGrants = default,
        short ownerPriority = 255)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(target);

        if (IsStandingOwner(caller, ownerPriority))
        {
            return true;
        }

        return HasStrictPriorityAuthority(caller, target.Priority, ownerPriority) &&
               CALLER_COVERS_GRANT_SET(caller.Grants, target.Grants, knownGrants);
    }

    private static bool CALLER_COVERS_GRANT_SET(
        RbacGrantSet callerGrants,
        RbacGrantSet targetGrants,
        ReadOnlySpan<string> knownGrants)
    {
        if (targetGrants.DenyAll)
        {
            return true;
        }

        if (callerGrants.DenyAll)
        {
            return !targetGrants.HasWildcardAll &&
                   targetGrants.ExactGrants.Count == 0 &&
                   targetGrants.WildcardPrefixes.Length == 0;
        }

        // Caller explicit exact denies cannot be bypassed by assigning a role that grants them.
        foreach (string denied in callerGrants.ExactDenies)
        {
            if (targetGrants.HasGrant(denied))
            {
                return false;
            }
        }

        // Caller explicit denied prefixes cannot be bypassed unless the target also denies that prefix.
        for (int i = 0; i < callerGrants.DeniedPrefixes.Length; i++)
        {
            string deniedPrefix = callerGrants.DeniedPrefixes[i];
            if (HAS_COVERING_PREFIX(targetGrants.DeniedPrefixes, deniedPrefix))
            {
                continue;
            }

            if (targetGrants.HasWildcardAll)
            {
                return false;
            }

            foreach (string exact in targetGrants.ExactGrants)
            {
                if (exact.StartsWith(deniedPrefix, StringComparison.OrdinalIgnoreCase) &&
                    targetGrants.HasGrant(exact))
                {
                    return false;
                }
            }

            for (int wp = 0; wp < targetGrants.WildcardPrefixes.Length; wp++)
            {
                string targetPrefix = targetGrants.WildcardPrefixes[wp];
                if (targetPrefix.StartsWith(deniedPrefix, StringComparison.OrdinalIgnoreCase) ||
                    deniedPrefix.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (targetGrants.HasWildcardAll && !callerGrants.HasWildcardAll)
        {
            return false;
        }

        foreach (string exact in targetGrants.ExactGrants)
        {
            if (targetGrants.HasGrant(exact) && !callerGrants.HasGrant(exact))
            {
                return false;
            }
        }

        for (int i = 0; i < targetGrants.WildcardPrefixes.Length; i++)
        {
            string prefix = targetGrants.WildcardPrefixes[i];
            if (callerGrants.HasWildcardAll)
            {
                continue;
            }

            if (knownGrants.IsEmpty)
            {
                if (!HAS_COVERING_PREFIX(callerGrants.WildcardPrefixes, prefix))
                {
                    return false;
                }

                continue;
            }

            for (int k = 0; k < knownGrants.Length; k++)
            {
                string known = knownGrants[k];
                if (known.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    targetGrants.HasGrant(known) &&
                    !callerGrants.HasGrant(known))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool HAS_COVERING_PREFIX(ImmutableArray<string> prefixes, string candidate)
    {
        for (int i = 0; i < prefixes.Length; i++)
        {
            if (candidate.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="assignments"/> includes a permanent (non-expiring)
    /// assignment for <paramref name="requiredRoleSlug"/> (useful for last-owner retention guards).
    /// </summary>
    /// <param name="assignments">The proposed role assignments.</param>
    /// <param name="requiredRoleSlug">The protected role slug (for example <c>owner</c>).</param>
    /// <returns><see langword="true"/> if a permanent assignment exists; otherwise, <see langword="false"/>.</returns>
    public static bool KeepsPermanentRole(IReadOnlyList<RoleAssignment> assignments, string requiredRoleSlug)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        ArgumentException.ThrowIfNullOrWhiteSpace(requiredRoleSlug);

        string normalized = requiredRoleSlug.Trim().ToLowerInvariant();
        for (int i = 0; i < assignments.Count; i++)
        {
            RoleAssignment assignment = assignments[i];
            if (string.Equals(assignment.RoleSlug, normalized, StringComparison.Ordinal) &&
                assignment.ExpiresAtUtc is null)
            {
                return true;
            }
        }

        return false;
    }
}
