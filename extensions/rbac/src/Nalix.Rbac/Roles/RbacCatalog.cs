// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;
using System.Collections.Immutable;
using Nalix.Abstractions.Security;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Internal;

namespace Nalix.Rbac.Roles;

/// <summary>
/// Immutable, compiled RBAC role catalog supporting O(1) role lookups, inheritance inspection,
/// and compilation of multi-role <see cref="RbacPrincipal"/> snapshots.
/// </summary>
public sealed class RbacCatalog
{
    private readonly FrozenDictionary<string, CompiledRole>.AlternateLookup<ReadOnlySpan<char>> _rolesLookup;

    /// <summary>
    /// Gets an empty <see cref="RbacCatalog"/> containing no roles.
    /// </summary>
    public static RbacCatalog Empty { get; } = new(
        catalogEpoch: 0,
        FrozenDictionary<string, CompiledRole>.Empty,
        [],
        FrozenSet<string>.Empty);

    internal RbacCatalog(
        ulong catalogEpoch,
        FrozenDictionary<string, CompiledRole> roles,
        ImmutableArray<string> fallbackRoles,
        FrozenSet<string> explicitOnlyGrants)
    {
        this.CatalogEpoch = catalogEpoch;
        this.Roles = roles;
        this.FallbackRoles = fallbackRoles.IsDefault ? [] : fallbackRoles;
        this.ExplicitOnlyGrants = explicitOnlyGrants;
        _rolesLookup = roles.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>
    /// Gets the monotonic catalog compilation epoch.
    /// </summary>
    public ulong CatalogEpoch { get; }

    /// <summary>
    /// Gets all compiled roles keyed by lowercase slug.
    /// </summary>
    public FrozenDictionary<string, CompiledRole> Roles { get; }

    /// <summary>
    /// Gets the configured fallback role slugs assigned to subjects without explicit bindings.
    /// </summary>
    public ImmutableArray<string> FallbackRoles { get; }

    /// <summary>
    /// Gets the sensitive permission nodes/patterns withheld from wildcards across this catalog.
    /// </summary>
    public FrozenSet<string> ExplicitOnlyGrants { get; }

    /// <summary>
    /// Compiles an <see cref="RbacCatalog"/> from a list of <see cref="RoleDefinition"/> objects.
    /// </summary>
    /// <param name="definitions">The role definitions to compile and validate for acyclic inheritance.</param>
    /// <param name="explicitOnlyGrants">Optional sensitive permission nodes/patterns withheld from wildcards.</param>
    /// <param name="fallbackRoles">Optional fallback role slugs.</param>
    /// <param name="catalogEpoch">Catalog version epoch.</param>
    /// <returns>An immutable compiled <see cref="RbacCatalog"/>.</returns>
    public static RbacCatalog Compile(
        IReadOnlyList<RoleDefinition> definitions,
        IEnumerable<string>? explicitOnlyGrants = null,
        IEnumerable<string>? fallbackRoles = null,
        ulong catalogEpoch = 1)
        => RoleCatalogCompiler.Compile(definitions, explicitOnlyGrants, fallbackRoles, catalogEpoch);

    /// <summary>
    /// Compiles an <see cref="RbacCatalog"/> from a JSON document (Native AOT-safe via <see cref="System.Text.Json.JsonDocument"/>).
    /// </summary>
    /// <param name="json">The JSON role catalog string.</param>
    /// <param name="catalogEpoch">Catalog version epoch.</param>
    /// <returns>An immutable compiled <see cref="RbacCatalog"/>.</returns>
    public static RbacCatalog CompileFromJson(string json, ulong catalogEpoch = 1)
        => RoleCatalogCompiler.CompileFromJson(json, catalogEpoch);

    /// <summary>
    /// Attempts to retrieve a compiled role by slug.
    /// </summary>
    /// <param name="slug">The role slug.</param>
    /// <param name="role">When this method returns <see langword="true"/>, receives the compiled role.</param>
    /// <returns><see langword="true"/> if found; otherwise, <see langword="false"/>.</returns>
    public bool TryGetRole(string slug, out CompiledRole? role)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            role = null;
            return false;
        }

        return _rolesLookup.TryGetValue(slug.AsSpan().Trim(), out role);
    }

    /// <summary>
    /// Returns the slug of <paramref name="rootSlug"/> together with every role in this catalog that directly or transitively inherits from it.
    /// </summary>
    /// <param name="rootSlug">The parent role slug.</param>
    /// <returns>An array of affected role slugs.</returns>
    public ImmutableArray<string> CollectTransitivelyAffectedRoles(string rootSlug)
        => RoleCatalogCompiler.CollectTransitivelyAffectedRoles(this.Roles, rootSlug);

    /// <summary>
    /// Compiles an <see cref="RbacPrincipal"/> from one or more <see cref="RoleAssignment"/> entries at <paramref name="nowUtc"/>.
    /// Returns <see langword="null"/> if no live, known roles remain.
    /// </summary>
    /// <param name="subjectId">The normalized subject identifier.</param>
    /// <param name="assignments">The role assignments to evaluate.</param>
    /// <param name="nowUtc">The current UTC timestamp used to prune expired assignments.</param>
    /// <param name="epoch">The monotonic principal epoch.</param>
    /// <param name="scopeId">Optional scope identifier.</param>
    /// <returns>The compiled <see cref="RbacPrincipal"/>, or <see langword="null"/> if no live role exists.</returns>
    public RbacPrincipal? CompilePrincipal(
        string subjectId,
        ReadOnlySpan<RoleAssignment> assignments,
        DateTimeOffset nowUtc,
        ulong epoch,
        string scopeId = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);

        if (assignments.IsEmpty)
        {
            return null;
        }

        List<RoleAssignment> liveAssignments = new(assignments.Length);
        List<string> slugs = new(assignments.Length);
        HashSet<string> slugSet = new(StringComparer.OrdinalIgnoreCase);
        List<RbacGrantSet> roleGrantSets = new(assignments.Length);

        PermissionLevel maxLevel = PermissionLevel.NONE;
        short maxPriority = short.MinValue;
        DateTimeOffset? earliestExpiry = null;

        for (int i = 0; i < assignments.Length; i++)
        {
            RoleAssignment assignment = assignments[i];
            if (!assignment.IsLiveAt(nowUtc))
            {
                continue;
            }

            if (!this.TryGetRole(assignment.RoleSlug, out CompiledRole? compiled) || compiled is null)
            {
                continue;
            }

            liveAssignments.Add(assignment);

            if (assignment.ExpiresAtUtc is { } exp && (earliestExpiry is null || exp < earliestExpiry.Value))
            {
                earliestExpiry = exp;
            }

            if (slugSet.Add(compiled.Slug))
            {
                slugs.Add(compiled.Slug);
                roleGrantSets.Add(compiled.Grants);
            }

            if (compiled.Level > maxLevel)
            {
                maxLevel = compiled.Level;
            }

            if (compiled.Priority > maxPriority)
            {
                maxPriority = compiled.Priority;
            }
        }

        if (liveAssignments.Count == 0 || maxLevel == PermissionLevel.NONE)
        {
            return null;
        }

        slugs.Sort(StringComparer.Ordinal);
        RbacGrantSet grantSet = RbacGrantSet.Merge(roleGrantSets, this.ExplicitOnlyGrants);

        return new RbacPrincipal(
            subjectId.Trim(),
            scopeId?.Trim() ?? string.Empty,
            epoch,
            this.CatalogEpoch,
            maxLevel,
            maxPriority == short.MinValue ? (short)0 : maxPriority,
            [.. slugs],
            slugSet.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            [.. liveAssignments],
            grantSet,
            earliestExpiry);
    }
}
