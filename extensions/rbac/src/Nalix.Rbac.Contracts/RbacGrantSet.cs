// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Nalix.Rbac.Contracts;

/// <summary>
/// Immutable, Native AOT-safe evaluator for RBAC permission nodes supporting exact matches,
/// wildcard prefixes (<c>prefix.*</c>), super-admin (<c>*</c>), explicit denies (<c>!node</c>, <c>!prefix.*</c>, <c>!*</c>),
/// and explicit-only grants withheld from wildcards.
/// </summary>
public sealed class RbacGrantSet
{
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _exactGrantsLookup;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _exactDeniesLookup;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _explicitOnlyLookup;

    /// <summary>
    /// Gets an empty <see cref="RbacGrantSet"/> that grants no permissions.
    /// </summary>
    public static RbacGrantSet Empty { get; } = new(
        hasWildcardAll: false,
        denyAll: false,
        FrozenSet<string>.Empty,
        [],
        FrozenSet<string>.Empty,
        [],
        FrozenSet<string>.Empty,
        [],
        string.Empty,
        string.Empty,
        string.Empty);

    private RbacGrantSet(
        bool hasWildcardAll,
        bool denyAll,
        FrozenSet<string> exactGrants,
        ImmutableArray<string> wildcardPrefixes,
        FrozenSet<string> exactDenies,
        ImmutableArray<string> deniedPrefixes,
        FrozenSet<string> explicitOnlyGrants,
        ImmutableArray<string> explicitOnlyPrefixes,
        string wireGrants,
        string wireDenies,
        string wireExplicitOnly)
    {
        this.HasWildcardAll = hasWildcardAll;
        this.DenyAll = denyAll;
        this.ExactGrants = exactGrants;
        this.WildcardPrefixes = wildcardPrefixes;
        this.ExactDenies = exactDenies;
        this.DeniedPrefixes = deniedPrefixes;
        this.ExplicitOnlyGrants = explicitOnlyGrants;
        this.ExplicitOnlyPrefixes = explicitOnlyPrefixes;
        this.WireGrants = wireGrants;
        this.WireDenies = wireDenies;
        this.WireExplicitOnly = wireExplicitOnly;

        _exactGrantsLookup = exactGrants.GetAlternateLookup<ReadOnlySpan<char>>();
        _exactDeniesLookup = exactDenies.GetAlternateLookup<ReadOnlySpan<char>>();
        _explicitOnlyLookup = explicitOnlyGrants.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>
    /// Gets a value indicating whether the <c>*</c> wildcard grant is active.
    /// </summary>
    public bool HasWildcardAll { get; }

    /// <summary>
    /// Gets a value indicating whether an explicit <c>!*</c> deny-all rule is active.
    /// </summary>
    public bool DenyAll { get; }

    /// <summary>
    /// Gets the exact lowercase permission nodes granted by this set.
    /// </summary>
    public FrozenSet<string> ExactGrants { get; }

    /// <summary>
    /// Gets the dot-terminated wildcard prefixes (for example <c>chat.channel.</c>).
    /// </summary>
    public ImmutableArray<string> WildcardPrefixes { get; }

    /// <summary>
    /// Gets the exact lowercase permission nodes explicitly denied by this set.
    /// </summary>
    public FrozenSet<string> ExactDenies { get; }

    /// <summary>
    /// Gets the dot-terminated prefixes explicitly denied by this set.
    /// </summary>
    public ImmutableArray<string> DeniedPrefixes { get; }

    /// <summary>
    /// Gets the exact lowercase permission nodes that wildcards cannot grant implicitly.
    /// </summary>
    public FrozenSet<string> ExplicitOnlyGrants { get; }

    /// <summary>
    /// Gets the dot-terminated prefixes that wildcards cannot grant implicitly.
    /// </summary>
    public ImmutableArray<string> ExplicitOnlyPrefixes { get; }

    /// <summary>
    /// Gets the canonical semicolon-separated positive grants string for wire synchronization.
    /// </summary>
    public string WireGrants { get; }

    /// <summary>
    /// Gets the canonical semicolon-separated deny rules string (without leading <c>!</c>) for wire synchronization.
    /// </summary>
    public string WireDenies { get; }

    /// <summary>
    /// Gets the canonical semicolon-separated explicit-only rules string for wire synchronization.
    /// </summary>
    public string WireExplicitOnly { get; }

    /// <summary>
    /// Compiles a sequence of grant/deny rules and optional explicit-only rules into an <see cref="RbacGrantSet"/>.
    /// </summary>
    /// <param name="grants">Grant rules (supports <c>node</c>, <c>prefix.*</c>, <c>*</c>, <c>!node</c>, <c>!prefix.*</c>, <c>!*</c>).</param>
    /// <param name="explicitOnly">Optional sensitive permission nodes or <c>prefix.*</c> patterns withheld from wildcards.</param>
    /// <returns>An immutable compiled <see cref="RbacGrantSet"/>.</returns>
    public static RbacGrantSet Compile(
        IEnumerable<string>? grants,
        IEnumerable<string>? explicitOnly = null)
    {
        bool hasWildcardAll = false;
        bool denyAll = false;

        HashSet<string> exactGrants = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> wildcardPrefixes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> exactDenies = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> deniedPrefixes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> explicitOnlyExact = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> explicitOnlyPrefixes = new(StringComparer.OrdinalIgnoreCase);

        if (grants is not null)
        {
            foreach (string rawRule in grants)
            {
                ADD_RULE(
                    rawRule,
                    ref hasWildcardAll,
                    ref denyAll,
                    exactGrants,
                    wildcardPrefixes,
                    exactDenies,
                    deniedPrefixes);
            }
        }

        if (explicitOnly is not null)
        {
            foreach (string rawExplicit in explicitOnly)
            {
                ADD_EXPLICIT_ONLY(rawExplicit, explicitOnlyExact, explicitOnlyPrefixes);
            }
        }

        return FINALIZE(
            hasWildcardAll,
            denyAll,
            exactGrants,
            wildcardPrefixes,
            exactDenies,
            deniedPrefixes,
            explicitOnlyExact,
            explicitOnlyPrefixes);
    }

    /// <summary>
    /// Merges multiple compiled <see cref="RbacGrantSet"/> instances across a subject's assigned roles.
    /// Positive grants are unioned, while any explicit deny (<c>!node</c>, <c>!prefix.*</c>, <c>!*</c>)
    /// present on any role takes precedence over positive grants from other roles.
    /// </summary>
    /// <param name="sets">The compiled role grant sets to merge.</param>
    /// <param name="explicitOnly">Optional additional explicit-only nodes or prefixes withheld from wildcards.</param>
    /// <returns>An immutable merged <see cref="RbacGrantSet"/>.</returns>
    public static RbacGrantSet Merge(
        IReadOnlyList<RbacGrantSet> sets,
        IEnumerable<string>? explicitOnly = null)
    {
        ArgumentNullException.ThrowIfNull(sets);

        bool hasWildcardAll = false;
        bool denyAll = false;

        HashSet<string> exactGrants = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> wildcardPrefixes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> exactDenies = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> deniedPrefixes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> explicitOnlyExact = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> explicitOnlyPrefixes = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < sets.Count; i++)
        {
            RbacGrantSet set = sets[i];
            if (set.HasWildcardAll)
            {
                hasWildcardAll = true;
            }

            if (set.DenyAll)
            {
                denyAll = true;
            }

            foreach (string exact in set.ExactGrants)
            {
                _ = exactGrants.Add(exact);
            }

            for (int p = 0; p < set.WildcardPrefixes.Length; p++)
            {
                _ = wildcardPrefixes.Add(set.WildcardPrefixes[p]);
            }

            foreach (string deny in set.ExactDenies)
            {
                _ = exactDenies.Add(deny);
            }

            for (int p = 0; p < set.DeniedPrefixes.Length; p++)
            {
                _ = deniedPrefixes.Add(set.DeniedPrefixes[p]);
            }

            foreach (string exp in set.ExplicitOnlyGrants)
            {
                _ = explicitOnlyExact.Add(exp);
            }

            for (int p = 0; p < set.ExplicitOnlyPrefixes.Length; p++)
            {
                _ = explicitOnlyPrefixes.Add(set.ExplicitOnlyPrefixes[p]);
            }
        }

        if (explicitOnly is not null)
        {
            foreach (string rawExplicit in explicitOnly)
            {
                ADD_EXPLICIT_ONLY(rawExplicit, explicitOnlyExact, explicitOnlyPrefixes);
            }
        }

        if (denyAll)
        {
            hasWildcardAll = false;
            exactGrants.Clear();
            wildcardPrefixes.Clear();
        }
        else
        {
            foreach (string deny in exactDenies)
            {
                _ = exactGrants.Remove(deny);
            }

            for (int i = 0; i < deniedPrefixes.Count; i++)
            {
                // Handled below via RemoveWhere on prefix sets.
            }

            foreach (string denyPrefix in deniedPrefixes)
            {
                _ = wildcardPrefixes.Remove(denyPrefix);
                _ = exactGrants.RemoveWhere(g => g.StartsWith(denyPrefix, StringComparison.OrdinalIgnoreCase));
            }
        }

        return FINALIZE(
            hasWildcardAll,
            denyAll,
            exactGrants,
            wildcardPrefixes,
            exactDenies,
            deniedPrefixes,
            explicitOnlyExact,
            explicitOnlyPrefixes);
    }

    /// <summary>
    /// Reconstructs an <see cref="RbacGrantSet"/> from wire-synchronized <see cref="RbacSync"/> fields.
    /// </summary>
    /// <param name="grants">Semicolon-separated positive grants.</param>
    /// <param name="denies">Semicolon-separated deny rules.</param>
    /// <param name="explicitOnly">Semicolon-separated explicit-only rules.</param>
    /// <param name="hasWildcardAll">Whether the <c>*</c> wildcard grant is active.</param>
    /// <returns>An immutable <see cref="RbacGrantSet"/>.</returns>
    public static RbacGrantSet FromWire(
        string? grants,
        string? denies,
        string? explicitOnly,
        bool hasWildcardAll)
    {
        bool resolvedWildcardAll = hasWildcardAll;
        bool denyAll = false;

        HashSet<string> exactGrants = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> wildcardPrefixes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> exactDenies = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> deniedPrefixes = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> explicitOnlyExact = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> explicitOnlyPrefixes = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(grants))
        {
            foreach (string token in SPLIT_TOKENS(grants))
            {
                ADD_RULE(
                    token,
                    ref resolvedWildcardAll,
                    ref denyAll,
                    exactGrants,
                    wildcardPrefixes,
                    exactDenies,
                    deniedPrefixes);
            }
        }

        if (!string.IsNullOrWhiteSpace(denies))
        {
            foreach (string token in SPLIT_TOKENS(denies))
            {
                string trimmed = token.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (trimmed.AsSpan().StartsWith('!'))
                {
                    ADD_RULE(
                        trimmed,
                        ref resolvedWildcardAll,
                        ref denyAll,
                        exactGrants,
                        wildcardPrefixes,
                        exactDenies,
                        deniedPrefixes);
                }
                else
                {
                    ADD_RULE(
                        "!" + trimmed,
                        ref resolvedWildcardAll,
                        ref denyAll,
                        exactGrants,
                        wildcardPrefixes,
                        exactDenies,
                        deniedPrefixes);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitOnly))
        {
            foreach (string token in SPLIT_TOKENS(explicitOnly))
            {
                ADD_EXPLICIT_ONLY(token, explicitOnlyExact, explicitOnlyPrefixes);
            }
        }

        return FINALIZE(
            resolvedWildcardAll,
            denyAll,
            exactGrants,
            wildcardPrefixes,
            exactDenies,
            deniedPrefixes,
            explicitOnlyExact,
            explicitOnlyPrefixes);
    }

    /// <summary>
    /// Evaluates whether this set grants <paramref name="grant"/> in O(1) for exact rules without heap allocation.
    /// </summary>
    /// <param name="grant">The permission node to evaluate.</param>
    /// <returns><see langword="true"/> if granted and not denied; otherwise, <see langword="false"/>.</returns>
    public bool HasGrant(string grant)
        => !string.IsNullOrWhiteSpace(grant) && this.HasGrant(grant.AsSpan());

    /// <summary>
    /// Evaluates whether this set grants <paramref name="grant"/> without heap allocation.
    /// </summary>
    /// <param name="grant">The permission node span to evaluate.</param>
    /// <returns><see langword="true"/> if granted and not denied; otherwise, <see langword="false"/>.</returns>
    public bool HasGrant(ReadOnlySpan<char> grant)
    {
        ReadOnlySpan<char> trimmed = grant.Trim();
        if (trimmed.IsEmpty || this.DenyAll)
        {
            return false;
        }

        // 1. Explicit denies always win over allows and wildcards.
        if (_exactDeniesLookup.Contains(trimmed))
        {
            return false;
        }

        for (int i = 0; i < this.DeniedPrefixes.Length; i++)
        {
            if (trimmed.StartsWith(this.DeniedPrefixes[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 2. Explicit grants satisfy even explicit-only sensitive nodes.
        if (_exactGrantsLookup.Contains(trimmed))
        {
            return true;
        }

        // 3. Explicit-only nodes are never granted implicitly by * or prefix.*.
        if (_explicitOnlyLookup.Contains(trimmed))
        {
            return false;
        }

        for (int i = 0; i < this.ExplicitOnlyPrefixes.Length; i++)
        {
            if (trimmed.StartsWith(this.ExplicitOnlyPrefixes[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 4. Wildcard grants.
        if (this.HasWildcardAll)
        {
            return true;
        }

        for (int i = 0; i < this.WildcardPrefixes.Length; i++)
        {
            if (trimmed.StartsWith(this.WildcardPrefixes[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates whether this set satisfies <paramref name="grants"/> according to <paramref name="match"/>.
    /// </summary>
    /// <param name="grants">The required permission nodes.</param>
    /// <param name="match">Whether all grants or at least one grant must be satisfied.</param>
    /// <returns><see langword="true"/> if satisfied; otherwise, <see langword="false"/>.</returns>
    public bool Matches(ReadOnlySpan<string> grants, GrantMatch match = GrantMatch.All)
    {
        if (grants.IsEmpty)
        {
            return true;
        }

        if (match == GrantMatch.Any)
        {
            for (int i = 0; i < grants.Length; i++)
            {
                if (this.HasGrant(grants[i]))
                {
                    return true;
                }
            }

            return false;
        }

        for (int i = 0; i < grants.Length; i++)
        {
            if (!this.HasGrant(grants[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void ADD_RULE(
        string? rawRule,
        ref bool hasWildcardAll,
        ref bool denyAll,
        HashSet<string> exactGrants,
        HashSet<string> wildcardPrefixes,
        HashSet<string> exactDenies,
        HashSet<string> deniedPrefixes)
    {
        if (string.IsNullOrWhiteSpace(rawRule))
        {
            return;
        }

        string normalized = rawRule.Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return;
        }

        if (normalized.AsSpan().StartsWith('!'))
        {
            string target = normalized[1..].Trim();
            if (target.Length == 0)
            {
                return;
            }

            if (string.Equals(target, "*", StringComparison.Ordinal))
            {
                hasWildcardAll = false;
                exactGrants.Clear();
                wildcardPrefixes.Clear();
                denyAll = true;
            }
            else if (target.EndsWith(".*", StringComparison.Ordinal) && target.Length > 2)
            {
                string prefix = target[..^1];
                _ = wildcardPrefixes.Remove(prefix);
                _ = exactGrants.RemoveWhere(g => g.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                _ = deniedPrefixes.Add(prefix);
            }
            else
            {
                _ = exactGrants.Remove(target);
                _ = exactDenies.Add(target);
            }

            return;
        }

        if (string.Equals(normalized, "*", StringComparison.Ordinal))
        {
            denyAll = false;
            hasWildcardAll = true;
        }
        else if (normalized.EndsWith(".*", StringComparison.Ordinal) && normalized.Length > 2)
        {
            string prefix = normalized[..^1];
            _ = deniedPrefixes.Remove(prefix);
            _ = wildcardPrefixes.Add(prefix);
        }
        else
        {
            _ = exactDenies.Remove(normalized);
            _ = exactGrants.Add(normalized);
        }
    }

    private static void ADD_EXPLICIT_ONLY(
        string? rawRule,
        HashSet<string> explicitOnlyExact,
        HashSet<string> explicitOnlyPrefixes)
    {
        if (string.IsNullOrWhiteSpace(rawRule))
        {
            return;
        }

        string normalized = rawRule.Trim().ToLowerInvariant();
        if (normalized.AsSpan().StartsWith('!'))
        {
            normalized = normalized[1..].Trim();
        }

        if (normalized.Length == 0 || string.Equals(normalized, "*", StringComparison.Ordinal))
        {
            return;
        }

        if (normalized.EndsWith(".*", StringComparison.Ordinal) && normalized.Length > 2)
        {
            _ = explicitOnlyPrefixes.Add(normalized[..^1]);
        }
        else
        {
            _ = explicitOnlyExact.Add(normalized);
        }
    }

    private static RbacGrantSet FINALIZE(
        bool hasWildcardAll,
        bool denyAll,
        HashSet<string> exactGrants,
        HashSet<string> wildcardPrefixes,
        HashSet<string> exactDenies,
        HashSet<string> deniedPrefixes,
        HashSet<string> explicitOnlyExact,
        HashSet<string> explicitOnlyPrefixes)
    {
        if (!hasWildcardAll &&
            !denyAll &&
            exactGrants.Count == 0 &&
            wildcardPrefixes.Count == 0 &&
            exactDenies.Count == 0 &&
            deniedPrefixes.Count == 0 &&
            explicitOnlyExact.Count == 0 &&
            explicitOnlyPrefixes.Count == 0)
        {
            return Empty;
        }

        ImmutableArray<string> grantPrefixArray = [.. wildcardPrefixes.OrderBy(static p => p, StringComparer.Ordinal)];
        ImmutableArray<string> denyPrefixArray = [.. deniedPrefixes.OrderBy(static p => p, StringComparer.Ordinal)];
        ImmutableArray<string> explicitPrefixArray = [.. explicitOnlyPrefixes.OrderBy(static p => p, StringComparer.Ordinal)];

        List<string> grantWireParts = [];
        if (hasWildcardAll)
        {
            grantWireParts.Add("*");
        }

        foreach (string prefix in grantPrefixArray)
        {
            grantWireParts.Add(prefix + "*");
        }

        foreach (string exact in exactGrants.OrderBy(static g => g, StringComparer.Ordinal))
        {
            grantWireParts.Add(exact);
        }

        List<string> denyWireParts = [];
        if (denyAll)
        {
            denyWireParts.Add("*");
        }

        foreach (string prefix in denyPrefixArray)
        {
            denyWireParts.Add(prefix + "*");
        }

        foreach (string exact in exactDenies.OrderBy(static d => d, StringComparer.Ordinal))
        {
            denyWireParts.Add(exact);
        }

        List<string> explicitWireParts = [];
        foreach (string prefix in explicitPrefixArray)
        {
            explicitWireParts.Add(prefix + "*");
        }

        foreach (string exact in explicitOnlyExact.OrderBy(static e => e, StringComparer.Ordinal))
        {
            explicitWireParts.Add(exact);
        }

        return new RbacGrantSet(
            hasWildcardAll,
            denyAll,
            exactGrants.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            grantPrefixArray,
            exactDenies.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            denyPrefixArray,
            explicitOnlyExact.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            explicitPrefixArray,
            string.Join(";", grantWireParts),
            string.Join(";", denyWireParts),
            string.Join(";", explicitWireParts));
    }

    private static string[] SPLIT_TOKENS(string input)
        => input.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
