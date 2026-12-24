// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Collections.Frozen;
using Nalix.Abstractions.Security;

namespace Nalix.Identity.Internal;

internal sealed class AccessPolicy
{
    private static readonly SearchValues<char> s_clauseSeparators = SearchValues.Create(";\r\n");

    private readonly FrozenDictionary<string, LevelMask> _emails;
    private readonly FrozenDictionary<string, LevelMask> _domains;
    private readonly FrozenDictionary<string, LevelMask>.AlternateLookup<ReadOnlySpan<char>> _emailLookup;
    private readonly FrozenDictionary<string, LevelMask>.AlternateLookup<ReadOnlySpan<char>> _domainLookup;

    private AccessPolicy(
        FrozenDictionary<string, LevelMask> emails,
        FrozenDictionary<string, LevelMask> domains)
    {
        _emails = emails;
        _domains = domains;
        _emailLookup = emails.GetAlternateLookup<ReadOnlySpan<char>>();
        _domainLookup = domains.GetAlternateLookup<ReadOnlySpan<char>>();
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

        Dictionary<string, LevelMask> emailMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, LevelMask> domainMap = new(StringComparer.OrdinalIgnoreCase);

        PARSE_RULES(options.AllowedEmails, isDomain: false, defaultLevel, emailMap);
        PARSE_RULES(options.AllowedDomains, isDomain: true, defaultLevel, domainMap);

        FrozenDictionary<string, LevelMask> frozenEmails = emailMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        FrozenDictionary<string, LevelMask> frozenDomains = domainMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        return new AccessPolicy(frozenEmails, frozenDomains);
    }

    public bool IsAllowed(string verifiedEmail, PermissionLevel requestedLevel, out string normalizedEmail)
    {
        normalizedEmail = string.Empty;
        if (requestedLevel == PermissionLevel.NONE || string.IsNullOrEmpty(verifiedEmail))
        {
            return false;
        }

        ReadOnlySpan<char> span = verifiedEmail.AsSpan();
        if (!TRY_VALIDATE_EMAIL_SPAN(span, out int atIndex, out bool isAlreadyTrimmedAndLower))
        {
            return this.IsAllowed(span, requestedLevel, out normalizedEmail);
        }

        if (isAlreadyTrimmedAndLower &&
            ((_emailLookup.TryGetValue(span, out LevelMask emailMask) && emailMask.Contains(requestedLevel)) ||
             (_domainLookup.TryGetValue(span[(atIndex + 1)..], out LevelMask domainMask) && domainMask.Contains(requestedLevel))))
        {
            normalizedEmail = verifiedEmail;
            return true;
        }

        return this.IsAllowed(span, requestedLevel, out normalizedEmail);
    }

    public bool IsAllowed(ReadOnlySpan<char> verifiedEmail, PermissionLevel requestedLevel, out string normalizedEmail)
    {
        normalizedEmail = string.Empty;
        if (requestedLevel == PermissionLevel.NONE)
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = verifiedEmail.Trim();
        if (!TRY_VALIDATE_EMAIL_SPAN(trimmed, out int atIndex, out _))
        {
            return false;
        }

        char[]? rented = null;
        Span<char> lower = trimmed.Length <= 512
            ? stackalloc char[512]
            : (rented = ArrayPool<char>.Shared.Rent(trimmed.Length));

        try
        {
            int written = trimmed.ToLowerInvariant(lower);
            ReadOnlySpan<char> normalizedSpan = lower[..written];

            bool allowed =
                (_emailLookup.TryGetValue(normalizedSpan, out LevelMask emailMask) && emailMask.Contains(requestedLevel)) ||
                (_domainLookup.TryGetValue(normalizedSpan[(atIndex + 1)..], out LevelMask domainMask) && domainMask.Contains(requestedLevel));

            if (allowed)
            {
                normalizedEmail = new string(normalizedSpan);
                return true;
            }

            return false;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    internal static bool TryNormalizeEmail(string? raw, out string normalized)
        => TryNormalizeEmail(raw.AsSpan(), out normalized);

    internal static bool TryNormalizeEmail(ReadOnlySpan<char> raw, out string normalized)
    {
        normalized = string.Empty;
        ReadOnlySpan<char> trimmed = raw.Trim();
        if (!TRY_VALIDATE_EMAIL_SPAN(trimmed, out _, out _))
        {
            return false;
        }

        normalized = TO_LOWER_STRING(trimmed);
        return true;
    }

    internal static bool TryNormalizeDomain(string? raw, out string normalized)
        => TryNormalizeDomain(raw.AsSpan(), out normalized);

    internal static bool TryNormalizeDomain(ReadOnlySpan<char> raw, out string normalized)
    {
        normalized = string.Empty;
        ReadOnlySpan<char> span = raw.Trim();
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

        normalized = TO_LOWER_STRING(span);
        return true;
    }

    private static bool TRY_VALIDATE_EMAIL_SPAN(ReadOnlySpan<char> trimmed, out int atIndex, out bool isAlreadyTrimmedAndLower)
    {
        atIndex = -1;
        isAlreadyTrimmedAndLower = true;

        if (trimmed.IsEmpty)
        {
            return false;
        }

        atIndex = trimmed.IndexOf('@');
        if (atIndex <= 0 || atIndex >= trimmed.Length - 1)
        {
            return false;
        }

        if (trimmed[(atIndex + 1)..].IndexOf('@') >= 0)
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

            if (char.IsUpper(c))
            {
                isAlreadyTrimmedAndLower = false;
            }
        }

        return true;
    }

    private static string TO_LOWER_STRING(ReadOnlySpan<char> span)
    {
        char[]? rented = null;
        Span<char> lower = span.Length <= 512
            ? stackalloc char[512]
            : (rented = ArrayPool<char>.Shared.Rent(span.Length));

        try
        {
            int written = span.ToLowerInvariant(lower);
            return new string(lower[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static void PARSE_RULES(
        string? rawRules,
        bool isDomain,
        PermissionLevel defaultLevel,
        Dictionary<string, LevelMask> map)
    {
        if (string.IsNullOrWhiteSpace(rawRules))
        {
            return;
        }

        ReadOnlySpan<char> remaining = rawRules.AsSpan();
        while (!remaining.IsEmpty)
        {
            int clauseEnd = remaining.IndexOfAny(s_clauseSeparators);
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
        Dictionary<string, LevelMask> map)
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

                LevelMask parsedMask = PARSE_PIPE_LEVELS(levelsSpan);
                if (!parsedMask.IsEmpty)
                {
                    MERGE_MASK(map, normalizedTarget, parsedMask);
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
        => isDomain ? TryNormalizeDomain(span, out normalized) : TryNormalizeEmail(span, out normalized);

    private static LevelMask PARSE_PIPE_LEVELS(ReadOnlySpan<char> levelsSpan)
    {
        LevelMask mask = default;
        while (!levelsSpan.IsEmpty)
        {
            int pipe = levelsSpan.IndexOf('|');
            ReadOnlySpan<char> part = (pipe >= 0 ? levelsSpan[..pipe] : levelsSpan).Trim();
            levelsSpan = pipe >= 0 ? levelsSpan[(pipe + 1)..] : ReadOnlySpan<char>.Empty;

            if (TRY_PARSE_LEVEL(part, out PermissionLevel level))
            {
                mask = mask.With(level);
            }
        }

        return mask;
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

    private static void MERGE_MASK(Dictionary<string, LevelMask> map, string key, LevelMask mask)
    {
        _ = map.TryGetValue(key, out LevelMask existing);
        map[key] = existing.Merge(mask);
    }

    private static void MERGE_SINGLE(Dictionary<string, LevelMask> map, string key, PermissionLevel level)
    {
        _ = map.TryGetValue(key, out LevelMask existing);
        map[key] = existing.With(level);
    }

    private readonly struct LevelMask(ulong w0, ulong w1, ulong w2, ulong w3)
    {
        private readonly ulong _w0 = w0;
        private readonly ulong _w1 = w1;
        private readonly ulong _w2 = w2;
        private readonly ulong _w3 = w3;

        public bool IsEmpty => (_w0 | _w1 | _w2 | _w3) == 0;

        public LevelMask With(PermissionLevel level)
        {
            byte value = (byte)level;
            ulong bit = 1UL << (value & 63);
            return (value >> 6) switch
            {
                0 => new(_w0 | bit, _w1, _w2, _w3),
                1 => new(_w0, _w1 | bit, _w2, _w3),
                2 => new(_w0, _w1, _w2 | bit, _w3),
                _ => new(_w0, _w1, _w2, _w3 | bit)
            };
        }

        public LevelMask Merge(LevelMask other)
            => new(_w0 | other._w0, _w1 | other._w1, _w2 | other._w2, _w3 | other._w3);

        public bool Contains(PermissionLevel level)
        {
            byte value = (byte)level;
            ulong bit = 1UL << (value & 63);
            ulong word = (value >> 6) switch
            {
                0 => _w0,
                1 => _w1,
                2 => _w2,
                _ => _w3
            };
            return (word & bit) != 0;
        }
    }
}
