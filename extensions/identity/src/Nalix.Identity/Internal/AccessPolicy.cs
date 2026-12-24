// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Collections.Frozen;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Security;

namespace Nalix.Identity.Internal;

internal sealed class AccessPolicy
{
    private static readonly SearchValues<char> s_clauseSeparators = SearchValues.Create(";\r\n,");

    private readonly FrozenDictionary<string, PermissionLevel> _emails;
    private readonly FrozenDictionary<string, PermissionLevel> _domains;
    private readonly FrozenDictionary<string, PermissionLevel>.AlternateLookup<ReadOnlySpan<char>> _emailLookup;
    private readonly FrozenDictionary<string, PermissionLevel>.AlternateLookup<ReadOnlySpan<char>> _domainLookup;

    private AccessPolicy(
        FrozenDictionary<string, PermissionLevel> emails,
        FrozenDictionary<string, PermissionLevel> domains,
        PermissionLevel fallbackLevel)
    {
        _emails = emails;
        _domains = domains;
        _emailLookup = emails.GetAlternateLookup<ReadOnlySpan<char>>();
        _domainLookup = domains.GetAlternateLookup<ReadOnlySpan<char>>();
        this.FallbackLevel = fallbackLevel;
    }

    public PermissionLevel FallbackLevel { get; }

    public bool IsEmpty => _emails.Count == 0 && _domains.Count == 0 && this.FallbackLevel == PermissionLevel.NONE;

    public int EmailRuleCount => _emails.Count;

    public int DomainRuleCount => _domains.Count;

    public static AccessPolicy Build(IdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        Dictionary<string, PermissionLevel> emailMap = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, PermissionLevel> domainMap = new(StringComparer.OrdinalIgnoreCase);

        PARSE_BINDINGS(options.AccessBindings, emailMap, domainMap);

        return new AccessPolicy(
            emailMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            domainMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            options.FallbackLevel);
    }

    public bool TryResolve(
        string verifiedEmail,
        out PermissionLevel grantedLevel,
        out string normalizedEmail)
        => this.TryResolve(verifiedEmail.AsSpan(), out grantedLevel, out _, out normalizedEmail);

    public bool TryResolve(
        ReadOnlySpan<char> verifiedEmail,
        out PermissionLevel grantedLevel,
        out bool isFallback,
        out string normalizedEmail)
    {
        normalizedEmail = string.Empty;
        ReadOnlySpan<char> trimmed = verifiedEmail.Trim();
        if (!TRY_VALIDATE_EMAIL_SPAN(trimmed, out int atIndex, out bool isAlreadyLower))
        {
            grantedLevel = PermissionLevel.NONE;
            isFallback = false;
            return false;
        }

        if (isAlreadyLower)
        {
            if (_emailLookup.TryGetValue(trimmed, out grantedLevel) ||
                _domainLookup.TryGetValue(trimmed[(atIndex + 1)..], out grantedLevel))
            {
                isFallback = false;
                normalizedEmail = new string(trimmed);
                return true;
            }

            if (this.FallbackLevel != PermissionLevel.NONE)
            {
                grantedLevel = this.FallbackLevel;
                isFallback = true;
                normalizedEmail = new string(trimmed);
                return true;
            }

            grantedLevel = PermissionLevel.NONE;
            isFallback = false;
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

            if (_emailLookup.TryGetValue(normalizedSpan, out grantedLevel) ||
                _domainLookup.TryGetValue(normalizedSpan[(atIndex + 1)..], out grantedLevel))
            {
                isFallback = false;
                normalizedEmail = new string(normalizedSpan);
                return true;
            }

            if (this.FallbackLevel != PermissionLevel.NONE)
            {
                grantedLevel = this.FallbackLevel;
                isFallback = true;
                normalizedEmail = new string(normalizedSpan);
                return true;
            }

            grantedLevel = PermissionLevel.NONE;
            isFallback = false;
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

    public static bool TryNormalizeEmail(ReadOnlySpan<char> raw, out string normalized)
    {
        ReadOnlySpan<char> trimmed = raw.Trim();
        if (!TRY_VALIDATE_EMAIL_SPAN(trimmed, out _, out _))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = string.Create(trimmed.Length, trimmed, static (dest, src) => _ = src.ToLowerInvariant(dest));
        return true;
    }

    public static bool TryNormalizeDomain(ReadOnlySpan<char> raw, out string normalized)
    {
        ReadOnlySpan<char> trimmed = raw.Trim();
        if (trimmed.StartsWith('@'))
        {
            trimmed = trimmed[1..].Trim();
        }

        if (trimmed.IsEmpty ||
            trimmed.Length > 255 ||
            trimmed.IndexOf('@') >= 0 ||
            trimmed.IndexOf(' ') >= 0 ||
            trimmed.IndexOf('.') <= 0 ||
            trimmed[^1] == '.')
        {
            normalized = string.Empty;
            return false;
        }

        normalized = string.Create(trimmed.Length, trimmed, static (dest, src) => _ = src.ToLowerInvariant(dest));
        return true;
    }

    private static bool TRY_VALIDATE_EMAIL_SPAN(
        ReadOnlySpan<char> span,
        out int atIndex,
        out bool isAlreadyTrimmedAndLower)
    {
        atIndex = -1;
        isAlreadyTrimmedAndLower = true;

        if (span.IsEmpty || span.Length > 512)
        {
            return false;
        }

        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsWhiteSpace(c))
            {
                return false;
            }

            if (char.IsUpper(c))
            {
                isAlreadyTrimmedAndLower = false;
            }

            if (c == '@')
            {
                if (atIndex >= 0)
                {
                    return false;
                }

                atIndex = i;
            }
        }

        return atIndex > 0 && atIndex < span.Length - 1;
    }

    private static void PARSE_BINDINGS(
        string? rawBindings,
        Dictionary<string, PermissionLevel> emailMap,
        Dictionary<string, PermissionLevel> domainMap)
    {
        if (string.IsNullOrWhiteSpace(rawBindings))
        {
            return;
        }

        ReadOnlySpan<char> remaining = rawBindings.AsSpan();
        while (!remaining.IsEmpty)
        {
            int sep = remaining.IndexOfAny(s_clauseSeparators);
            ReadOnlySpan<char> clause = (sep >= 0 ? remaining[..sep] : remaining).Trim();
            remaining = sep >= 0 ? remaining[(sep + 1)..] : ReadOnlySpan<char>.Empty;

            if (clause.IsEmpty)
            {
                continue;
            }

            int eqIndex = clause.IndexOf('=');
            if (eqIndex <= 0 || eqIndex >= clause.Length - 1)
            {
                throw new ValidationException("AccessBindings entries must follow 'target=LEVEL' syntax.");
            }

            ReadOnlySpan<char> targetSpan = clause[..eqIndex].Trim();
            ReadOnlySpan<char> levelSpan = clause[(eqIndex + 1)..].Trim();

            if (!Enum.TryParse<PermissionLevel>(levelSpan, ignoreCase: true, out PermissionLevel parsedLevel) ||
                !Enum.IsDefined(parsedLevel) ||
                parsedLevel == PermissionLevel.NONE)
            {
                throw new ValidationException($"AccessBindings contains invalid PermissionLevel '{new string(levelSpan)}'.");
            }

            int atIndex = targetSpan.IndexOf('@');
            if (atIndex > 0)
            {
                if (!TryNormalizeEmail(targetSpan, out string normalizedEmail))
                {
                    throw new ValidationException("AccessBindings contains an invalid email target.");
                }

                KEEP_HIGHER(emailMap, normalizedEmail, parsedLevel);
            }
            else
            {
                if (!TryNormalizeDomain(targetSpan, out string normalizedDomain))
                {
                    throw new ValidationException("AccessBindings contains an invalid domain target.");
                }

                KEEP_HIGHER(domainMap, normalizedDomain, parsedLevel);
            }
        }
    }

    private static void KEEP_HIGHER(Dictionary<string, PermissionLevel> map, string key, PermissionLevel level)
    {
        if (!map.TryGetValue(key, out PermissionLevel existing) || level > existing)
        {
            map[key] = level;
        }
    }
}
