// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using Nalix.Abstractions.Security;
using Nalix.Rbac.Contracts;

namespace Nalix.Rbac.Roles;

/// <summary>
/// Represents a pre-flattened, Native AOT-safe RBAC role compiled from a <see cref="RoleDefinition"/> and its ancestors.
/// </summary>
public sealed class CompiledRole
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CompiledRole"/> class.
    /// </summary>
    /// <param name="slug">The canonical lowercase role slug.</param>
    /// <param name="priority">The numeric authority rank used for anti-escalation checks.</param>
    /// <param name="level">The coarse Nalix transport <see cref="PermissionLevel"/>.</param>
    /// <param name="inherits">The direct parent role slugs.</param>
    /// <param name="grants">The flattened <see cref="RbacGrantSet"/>.</param>
    /// <param name="rawEffectiveRules">The flattened ordered rule strings inherited and declared by this role.</param>
    public CompiledRole(
        string slug,
        short priority,
        PermissionLevel level,
        ImmutableArray<string> inherits,
        RbacGrantSet grants,
        ImmutableArray<string> rawEffectiveRules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        ArgumentNullException.ThrowIfNull(grants);

        this.Slug = slug;
        this.Priority = priority;
        this.Level = level;
        this.Inherits = inherits.IsDefault ? [] : inherits;
        this.Grants = grants;
        this.RawEffectiveRules = rawEffectiveRules.IsDefault ? [] : rawEffectiveRules;
    }

    /// <summary>
    /// Gets the canonical lowercase role slug.
    /// </summary>
    public string Slug { get; }

    /// <summary>
    /// Gets the numeric authority rank used for anti-escalation checks.
    /// </summary>
    public short Priority { get; }

    /// <summary>
    /// Gets the coarse Nalix transport <see cref="PermissionLevel"/>.
    /// </summary>
    public PermissionLevel Level { get; }

    /// <summary>
    /// Gets the direct parent role slugs.
    /// </summary>
    public ImmutableArray<string> Inherits { get; }

    /// <summary>
    /// Gets the flattened <see cref="RbacGrantSet"/> evaluated in O(1) for exact nodes.
    /// </summary>
    public RbacGrantSet Grants { get; }

    /// <summary>
    /// Gets the flattened effective grant/deny rule strings (ancestors first, then this role).
    /// </summary>
    public ImmutableArray<string> RawEffectiveRules { get; }

    /// <summary>
    /// Evaluates whether this role grants <paramref name="grant"/>.
    /// </summary>
    /// <param name="grant">The permission node to evaluate.</param>
    /// <returns><see langword="true"/> if granted and not denied; otherwise, <see langword="false"/>.</returns>
    public bool HasGrant(string grant) => this.Grants.HasGrant(grant);

    /// <summary>
    /// Evaluates whether this role grants <paramref name="grant"/> without heap allocation.
    /// </summary>
    /// <param name="grant">The permission node span to evaluate.</param>
    /// <returns><see langword="true"/> if granted and not denied; otherwise, <see langword="false"/>.</returns>
    public bool HasGrant(ReadOnlySpan<char> grant) => this.Grants.HasGrant(grant);
}
