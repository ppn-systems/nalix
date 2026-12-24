// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;
using Nalix.Abstractions.Security;

namespace Nalix.Identity.Internal;

internal sealed class AccessPolicy
{
    private readonly FrozenDictionary<string, FrozenSet<PermissionLevel>> _emails;
    private readonly FrozenDictionary<string, FrozenSet<PermissionLevel>> _domains;

    private AccessPolicy(
        FrozenDictionary<string, FrozenSet<PermissionLevel>> emails,
        FrozenDictionary<string, FrozenSet<PermissionLevel>> domains)
    {
        _emails = emails;
        _domains = domains;
    }

    public bool IsEmpty => _emails.Count == 0 && _domains.Count == 0;

    public int EmailRuleCount => _emails.Count;

    public int DomainRuleCount => _domains.Count;

    public static AccessPolicy Build(IdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        PermissionLevel defaultLevel = options.DefaultPermissionLevel == PermissionLevel.NONE
            ? PermissionLevel.OBSERVER
            : options.DefaultPermissionLevel;

        Dictionary<string, HashSet<PermissionLevel>> emailMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<PermissionLevel>> domainMap = new(StringComparer.OrdinalIgnoreCase);

        PARSE_RULES(options.AllowedEmails, isDomain: false, defaultLevel, emailMap);
        PARSE_RULES(options.AllowedDomains, isDomain: true, defaultLevel, domainMap);

        FrozenDictionary<string, FrozenSet<PermissionLevel>> frozenEmails = emailMap.ToFrozenDictionary(
            static pair => pair.Key,
            static pair => pair.Value.ToFrozenSet(),
            StringComparer.OrdinalIgnoreCase);

        FrozenDictionary<string, FrozenSet<PermissionLevel>> frozenDomains = domainMap.ToFrozenDictionary(
            static pair => pair.Key,
            static pair => pair.Value.ToFrozenSet(),
            StringComparer.OrdinalIgnoreCase);

        return new AccessPolicy(frozenEmails, frozenDomains);
    }

    public bool IsAllowed(string verifiedEmail, PermissionLevel requestedLevel, out string normalizedEmail)
    {
        normalizedEmail = string.Empty;
        if (requestedLevel == PermissionLevel.NONE || !TryNormalizeEmail(verifiedEmail, out string email))
        {
            return false;
        }

        normalizedEmail = email;

        if (_emails.TryGetValue(email, out FrozenSet<PermissionLevel>? emailLevels) &&
            emailLevels.Contains(requestedLevel))
        {
            return true;
        }

        int atIndex = email.AsSpan().IndexOf('@');
        string domain = email[(atIndex + 1)..];
        return _domains.TryGetValue(domain, out FrozenSet<PermissionLevel>? domainLevels) &&
               domainLevels.Contains(requestedLevel);
    }

    internal static bool TryNormalizeEmail(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        ReadOnlySpan<char> trimmedSpan = trimmed.AsSpan();
        int atIndex = trimmedSpan.IndexOf('@');
        if (atIndex <= 0 || atIndex >= trimmed.Length - 1)
        {
            return false;
        }

        // Reject multiple '@' characters or any whitespace/control character inside the email.
        if (trimmedSpan[(atIndex + 1)..].IndexOf('@') >= 0)
        {
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }
        }

        normalized = trimmed.ToLowerInvariant();
        return true;
    }

    internal static bool TryNormalizeDomain(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.StartsWith('@'))
        {
            span = span[1..].Trim();
        }

        if (span.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c == '@' || char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }
        }

        normalized = span.ToString().ToLowerInvariant();
        return true;
    }

    private static void PARSE_RULES(
        string? rawRules,
        bool isDomain,
        PermissionLevel defaultLevel,
        Dictionary<string, HashSet<PermissionLevel>> map)
    {
        if (string.IsNullOrWhiteSpace(rawRules))
        {
            return;
        }

        ReadOnlySpan<char> remaining = rawRules.AsSpan();
        while (!remaining.IsEmpty)
        {
            int clauseEnd = remaining.IndexOfAny(';', '\r', '\n');
            ReadOnlySpan<char> clause = clauseEnd >= 0 ? remaining[..clauseEnd] : remaining;
            remaining = clauseEnd >= 0 ? remaining[(clauseEnd + 1)..] : ReadOnlySpan<char>.Empty;

            clause = clause.Trim();
            if (clause.IsEmpty)
            {
                continue;
            }

            PARSE_CLAUSE(clause, isDomain, defaultLevel, map);
        }
    }

    private static void PARSE_CLAUSE(
        ReadOnlySpan<char> clause,
        bool isDomain,
        PermissionLevel defaultLevel,
        Dictionary<string, HashSet<PermissionLevel>> map)
    {
        string? currentKey = null;

        while (!clause.IsEmpty)
        {
            int comma = clause.IndexOf(',');
            ReadOnlySpan<char> token = (comma >= 0 ? clause[..comma] : clause).Trim();
            clause = comma >= 0 ? clause[(comma + 1)..] : ReadOnlySpan<char>.Empty;

            if (token.IsEmpty)
            {
                continue;
            }

            int eqIndex = token.IndexOf('=');
            if (eqIndex >= 0)
            {
                ReadOnlySpan<char> targetSpan = token[..eqIndex].Trim();
                ReadOnlySpan<char> levelsSpan = token[(eqIndex + 1)..].Trim();

                if (!TRY_NORMALIZE_TARGET(targetSpan, isDomain, out string normalizedTarget))
                {
                    currentKey = null;
                    continue;
                }

                HashSet<PermissionLevel> parsedLevels = PARSE_PIPE_LEVELS(levelsSpan);
                if (parsedLevels.Count > 0)
                {
                    MERGE(map, normalizedTarget, parsedLevels);
                    currentKey = normalizedTarget;
                }
                else
                {
                    // Do not fall back to defaultLevel when an explicit '=' had invalid/empty level names.
                    currentKey = null;
                }

                continue;
            }

            if (currentKey is not null && TRY_PARSE_LEVEL(token, out PermissionLevel extraLevel))
            {
                MERGE_SINGLE(map, currentKey, extraLevel);
                continue;
            }

            currentKey = null;
            if (defaultLevel != PermissionLevel.NONE &&
                TRY_NORMALIZE_TARGET(token, isDomain, out string standaloneTarget))
            {
                MERGE_SINGLE(map, standaloneTarget, defaultLevel);
            }
        }
    }

    private static bool TRY_NORMALIZE_TARGET(ReadOnlySpan<char> span, bool isDomain, out string normalized)
    {
        string text = span.ToString();
        return isDomain ? TryNormalizeDomain(text, out normalized) : TryNormalizeEmail(text, out normalized);
    }

    private static HashSet<PermissionLevel> PARSE_PIPE_LEVELS(ReadOnlySpan<char> levelsSpan)
    {
        HashSet<PermissionLevel> levels = [];
        while (!levelsSpan.IsEmpty)
        {
            int pipe = levelsSpan.IndexOf('|');
            ReadOnlySpan<char> part = (pipe >= 0 ? levelsSpan[..pipe] : levelsSpan).Trim();
            levelsSpan = pipe >= 0 ? levelsSpan[(pipe + 1)..] : ReadOnlySpan<char>.Empty;

            if (TRY_PARSE_LEVEL(part, out PermissionLevel level))
            {
                _ = levels.Add(level);
            }
        }

        return levels;
    }

    private static bool TRY_PARSE_LEVEL(ReadOnlySpan<char> token, out PermissionLevel level)
    {
        if (!token.IsEmpty &&
            Enum.TryParse<PermissionLevel>(token, ignoreCase: true, out PermissionLevel parsed) &&
            Enum.IsDefined(parsed) &&
            parsed != PermissionLevel.NONE)
        {
            level = parsed;
            return true;
        }

        level = PermissionLevel.NONE;
        return false;
    }

    private static void MERGE(
        Dictionary<string, HashSet<PermissionLevel>> map,
        string key,
        IEnumerable<PermissionLevel> levels)
    {
        if (!map.TryGetValue(key, out HashSet<PermissionLevel>? existing))
        {
            existing = [];
            map[key] = existing;
        }

        foreach (PermissionLevel level in levels)
        {
            if (level != PermissionLevel.NONE)
            {
                _ = existing.Add(level);
            }
        }
    }

    private static void MERGE_SINGLE(
        Dictionary<string, HashSet<PermissionLevel>> map,
        string key,
        PermissionLevel level)
    {
        if (!map.TryGetValue(key, out HashSet<PermissionLevel>? existing))
        {
            existing = [];
            map[key] = existing;
        }

        _ = existing.Add(level);
    }
}
