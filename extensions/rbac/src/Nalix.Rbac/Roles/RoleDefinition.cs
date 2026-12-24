// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using Nalix.Abstractions.Security;

namespace Nalix.Rbac.Roles;

/// <summary>
/// Represents an uncompiled RBAC role definition prior to inheritance flattening.
/// </summary>
public sealed class RoleDefinition
{
    /// <summary>
    /// Maximum allowed length for a canonical role slug.
    /// </summary>
    public const int MaxSlugLength = 64;

    /// <summary>
    /// Initializes a new instance of the <see cref="RoleDefinition"/> class.
    /// </summary>
    /// <param name="slug">The unique role slug (normalized to lowercase).</param>
    /// <param name="priority">The numeric authority rank used for anti-escalation checks.</param>
    /// <param name="level">The coarse Nalix transport <see cref="PermissionLevel"/> associated with this role.</param>
    /// <param name="inherits">Optional parent role slugs inherited by this role.</param>
    /// <param name="grants">Grant and deny rules declared directly on this role.</param>
    public RoleDefinition(
        string slug,
        short priority = 0,
        PermissionLevel level = PermissionLevel.USER,
        ImmutableArray<string> inherits = default,
        ImmutableArray<string> grants = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        if (level == PermissionLevel.NONE || !Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "A defined non-NONE PermissionLevel is required.");
        }

        string normalizedSlug = slug.Trim().ToLowerInvariant();
        if (!IsValidSlug(normalizedSlug))
        {
            throw new ArgumentException(
                $"Invalid role slug '{slug}'. Slugs must be 1..{MaxSlugLength} characters using ASCII letters, digits, '_', '-', or '.'.",
                nameof(slug));
        }

        this.Slug = normalizedSlug;
        this.Priority = priority;
        this.Level = level;
        this.Inherits = inherits.IsDefault ? [] : inherits;
        this.Grants = grants.IsDefault ? [] : grants;
    }

    /// <summary>
    /// Validates whether <paramref name="slug"/> contains only safe role-identifier characters.
    /// </summary>
    /// <param name="slug">The trimmed role slug span to validate.</param>
    /// <returns><see langword="true"/> if valid; otherwise, <see langword="false"/>.</returns>
    public static bool IsValidSlug(ReadOnlySpan<char> slug)
    {
        if (slug.IsEmpty || slug.Length > MaxSlugLength)
        {
            return false;
        }

        for (int i = 0; i < slug.Length; i++)
        {
            char c = slug[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            {
                return false;
            }
        }

        return true;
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
    /// Gets the coarse Nalix transport <see cref="PermissionLevel"/> granted by this role.
    /// </summary>
    public PermissionLevel Level { get; }

    /// <summary>
    /// Gets the direct parent role slugs inherited by this role.
    /// </summary>
    public ImmutableArray<string> Inherits { get; }

    /// <summary>
    /// Gets the grant and deny rules declared directly on this role.
    /// </summary>
    public ImmutableArray<string> Grants { get; }
}
