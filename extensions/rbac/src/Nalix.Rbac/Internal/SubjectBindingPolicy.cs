// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Internal;

internal sealed class SubjectBindingPolicy
{
    private readonly FrozenDictionary<string, ImmutableArray<RoleAssignment>>.AlternateLookup<ReadOnlySpan<char>> _exactLookup;
    private readonly FrozenDictionary<string, ImmutableArray<RoleAssignment>>.AlternateLookup<ReadOnlySpan<char>> _domainLookup;

    private SubjectBindingPolicy(
        FrozenDictionary<string, ImmutableArray<RoleAssignment>> exactBindings,
        FrozenDictionary<string, ImmutableArray<RoleAssignment>> domainBindings,
        ImmutableArray<RoleAssignment> fallbackAssignments)
    {
        this.ExactBindings = exactBindings;
        this.DomainBindings = domainBindings;
        this.FallbackAssignments = fallbackAssignments;
        _exactLookup = exactBindings.GetAlternateLookup<ReadOnlySpan<char>>();
        _domainLookup = domainBindings.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public FrozenDictionary<string, ImmutableArray<RoleAssignment>> ExactBindings { get; }

    public FrozenDictionary<string, ImmutableArray<RoleAssignment>> DomainBindings { get; }

    public ImmutableArray<RoleAssignment> FallbackAssignments { get; }

    public int TotalBindingCount => this.ExactBindings.Count + this.DomainBindings.Count;

    public static SubjectBindingPolicy Build(string? bindingsText, RbacCatalog catalog)
    {
        Dictionary<string, ImmutableArray<RoleAssignment>> exact = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ImmutableArray<RoleAssignment>> domains = new(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(bindingsText))
        {
            string[] entries = bindingsText.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i];
                int eqIdx = entry.IndexOf('=', StringComparison.Ordinal);
                if (eqIdx <= 0 || eqIdx == entry.Length - 1)
                {
                    throw new ValidationException(
                        $"Invalid Bindings entry '{entry}'. Expected 'target=role1|role2'.");
                }

                string target = entry[..eqIdx].Trim().ToLowerInvariant();
                string rolesPart = entry[(eqIdx + 1)..].Trim();

                string[] roleSlugs = rolesPart.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (roleSlugs.Length == 0)
                {
                    throw new ValidationException($"Binding '{entry}' must specify at least one role.");
                }

                List<RoleAssignment> assignments = new(roleSlugs.Length);
                for (int r = 0; r < roleSlugs.Length; r++)
                {
                    string slug = roleSlugs[r].ToLowerInvariant();
                    if (!RoleDefinition.IsValidSlug(slug))
                    {
                        throw new ValidationException($"Binding '{entry}' contains invalid role slug '{slug}'.");
                    }

                    if (!catalog.TryGetRole(slug, out _))
                    {
                        throw new ValidationException($"Binding '{entry}' references unknown role '{slug}'.");
                    }

                    assignments.Add(new RoleAssignment(slug));
                }

                ImmutableArray<RoleAssignment> compiledAssignments = [.. assignments];

                if (target.AsSpan().StartsWith('@'))
                {
                    string domain = target[1..].Trim();
                    if (domain.Length == 0 || domain.Contains('@', StringComparison.Ordinal))
                    {
                        throw new ValidationException($"Invalid domain binding target '{target}'.");
                    }

                    domains[domain] = compiledAssignments;
                }
                else
                {
                    exact[target] = compiledAssignments;
                }
            }
        }

        List<RoleAssignment> fallbackList = new(catalog.FallbackRoles.Length);
        for (int i = 0; i < catalog.FallbackRoles.Length; i++)
        {
            fallbackList.Add(new RoleAssignment(catalog.FallbackRoles[i]));
        }

        return new SubjectBindingPolicy(
            exact.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            domains.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            [.. fallbackList]);
    }

    public bool TryResolve(
        string subjectId,
        string? providerSubjectKey,
        out ImmutableArray<RoleAssignment> assignments)
    {
        if (!string.IsNullOrWhiteSpace(providerSubjectKey) &&
            _exactLookup.TryGetValue(providerSubjectKey.AsSpan().Trim(), out assignments))
        {
            return true;
        }

        ReadOnlySpan<char> trimmedSubject = subjectId.AsSpan().Trim();
        if (!trimmedSubject.IsEmpty)
        {
            if (_exactLookup.TryGetValue(trimmedSubject, out assignments))
            {
                return true;
            }

            int atIndex = trimmedSubject.LastIndexOf('@');
            if (atIndex > 0 && atIndex < trimmedSubject.Length - 1)
            {
                ReadOnlySpan<char> domainSpan = trimmedSubject[(atIndex + 1)..];
                if (_domainLookup.TryGetValue(domainSpan, out assignments))
                {
                    return true;
                }
            }
        }

        if (!this.FallbackAssignments.IsEmpty)
        {
            assignments = this.FallbackAssignments;
            return true;
        }

        assignments = [];
        return false;
    }
}
