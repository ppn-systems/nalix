// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Nalix.Abstractions.Security;
using Nalix.Environment.IO;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Internal;

internal static class RoleCatalogCompiler
{
    public static RbacCatalog Compile(
        IReadOnlyList<RoleDefinition> definitions,
        IEnumerable<string>? explicitOnlyGrants,
        IEnumerable<string>? fallbackRoles,
        ulong catalogEpoch)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        Dictionary<string, RoleDefinition> bySlug = new(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < definitions.Count; i++)
        {
            RoleDefinition def = definitions[i];
            if (!bySlug.TryAdd(def.Slug, def))
            {
                throw new ValidationException($"Duplicate RBAC role slug '{def.Slug}'.");
            }
        }

        FrozenSet<string> explicitOnlySet = NormalizeExplicitOnly(explicitOnlyGrants);
        Dictionary<string, CompiledRole> compiled = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> visitState = new(StringComparer.OrdinalIgnoreCase); // 0=unvisited, 1=visiting, 2=done

        for (int i = 0; i < definitions.Count; i++)
        {
            _ = CompileRecursive(definitions[i].Slug, bySlug, compiled, visitState, explicitOnlySet);
        }

        ImmutableArray<string> normalizedFallback = NormalizeFallbackRoles(fallbackRoles, compiled);

        return new RbacCatalog(
            catalogEpoch,
            compiled.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            normalizedFallback,
            explicitOnlySet);
    }

    public static RbacCatalog CompileFromIni(
        string? rolesText,
        string? rolesJsonPath,
        string? explicitOnlyText,
        string? fallbackRolesText,
        ulong catalogEpoch)
    {
        Dictionary<string, RoleDefinition> mergedBySlug = new(StringComparer.OrdinalIgnoreCase);
        List<string> explicitOnly = [];
        List<string> fallbackRoles = [];

        if (!string.IsNullOrWhiteSpace(rolesJsonPath))
        {
            string resolvedPath = ResolveCatalogPath(rolesJsonPath);
            if (!File.Exists(resolvedPath))
            {
                throw new ValidationException($"RolesJsonPath file does not exist: '{resolvedPath}'.");
            }

            string json = File.ReadAllText(resolvedPath);
            ParseJsonRaw(json, out List<RoleDefinition> jsonDefinitions, out List<string> jsonExplicitOnly, out List<string> jsonFallbackRoles);
            for (int i = 0; i < jsonDefinitions.Count; i++)
            {
                RoleDefinition def = jsonDefinitions[i];
                mergedBySlug[def.Slug] = def;
            }

            explicitOnly.AddRange(jsonExplicitOnly);
            fallbackRoles.AddRange(jsonFallbackRoles);
        }

        if (!string.IsNullOrWhiteSpace(rolesText))
        {
            List<RoleDefinition> iniDefinitions = [];
            ParseIniRoles(rolesText, iniDefinitions);

            HashSet<string> seenInIni = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < iniDefinitions.Count; i++)
            {
                RoleDefinition def = iniDefinitions[i];
                if (!seenInIni.Add(def.Slug))
                {
                    throw new ValidationException($"Duplicate RBAC role slug '{def.Slug}' in INI Roles.");
                }

                mergedBySlug[def.Slug] = def;
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitOnlyText))
        {
            foreach (string token in explicitOnlyText.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                explicitOnly.Add(token);
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackRolesText))
        {
            fallbackRoles.Clear();
            foreach (string token in fallbackRolesText.Split([';', ',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                fallbackRoles.Add(token);
            }
        }

        return Compile([.. mergedBySlug.Values], explicitOnly, fallbackRoles, catalogEpoch);
    }

    public static RbacCatalog CompileFromJson(string json, ulong catalogEpoch = 1)
    {
        ParseJsonRaw(json, out List<RoleDefinition> definitions, out List<string> explicitOnly, out List<string> fallbackRoles);
        return Compile(definitions, explicitOnly, fallbackRoles, catalogEpoch);
    }

    private static string ResolveCatalogPath(string rolesJsonPath)
    {
        string trimmed = rolesJsonPath.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }

        string configRelative = Path.Combine(Directories.ConfigurationDirectory, trimmed);
        return File.Exists(configRelative)
            ? Path.GetFullPath(configRelative)
            : Path.GetFullPath(trimmed);
    }

    private static void ParseJsonRaw(
        string json,
        out List<RoleDefinition> definitions,
        out List<string> explicitOnly,
        out List<string> fallbackRoles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationException("RBAC JSON root must be a JSON object.");
        }

        if (!root.TryGetProperty("roles", out JsonElement rolesElement) || rolesElement.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationException("RBAC JSON must define a 'roles' object.");
        }

        explicitOnly = ReadOptionalStringArray(root, "explicitOnly");
        fallbackRoles = [];
        if (root.TryGetProperty("fallbackRoles", out JsonElement fallbackArray) && fallbackArray.ValueKind == JsonValueKind.Array)
        {
            ReadStringArrayInto(fallbackArray, "fallbackRoles", fallbackRoles);
        }
        else if (root.TryGetProperty("defaultRole", out JsonElement defaultRoleElem) &&
                 defaultRoleElem.ValueKind == JsonValueKind.String &&
                 !string.IsNullOrWhiteSpace(defaultRoleElem.GetString()))
        {
            fallbackRoles.Add(defaultRoleElem.GetString()!.Trim());
        }

        definitions = [];
        foreach (JsonProperty prop in rolesElement.EnumerateObject())
        {
            string slug = prop.Name.Trim().ToLowerInvariant();
            if (!RoleDefinition.IsValidSlug(slug) || prop.Value.ValueKind != JsonValueKind.Object)
            {
                throw new ValidationException($"Invalid role entry '{prop.Name}' in RBAC JSON.");
            }

            short priority = 0;
            if (prop.Value.TryGetProperty("priority", out JsonElement prioElem))
            {
                if (!prioElem.TryGetInt16(out priority))
                {
                    throw new ValidationException($"Role '{slug}' priority must be a valid Int16.");
                }
            }

            PermissionLevel level = PermissionLevel.USER;
            if (prop.Value.TryGetProperty("level", out JsonElement levelElem) &&
                levelElem.ValueKind == JsonValueKind.String)
            {
                string? rawLevel = levelElem.GetString();
                if (!Enum.TryParse(rawLevel, ignoreCase: true, out level) ||
                    level == PermissionLevel.NONE ||
                    !Enum.IsDefined(level))
                {
                    throw new ValidationException($"Role '{slug}' specifies invalid PermissionLevel '{rawLevel}'.");
                }
            }

            List<string> inherits = ReadOptionalStringArray(prop.Value, "inherits");
            List<string> rules = [];
            if (prop.Value.TryGetProperty("grants", out JsonElement grantsElem) && grantsElem.ValueKind == JsonValueKind.Array)
            {
                ReadStringArrayInto(grantsElem, "grants", rules);
            }

            if (prop.Value.TryGetProperty("permissions", out JsonElement permsElem) && permsElem.ValueKind == JsonValueKind.Array)
            {
                ReadStringArrayInto(permsElem, "permissions", rules);
            }

            if (prop.Value.TryGetProperty("denies", out JsonElement deniesElem) && deniesElem.ValueKind == JsonValueKind.Array)
            {
                List<string> denies = [];
                ReadStringArrayInto(deniesElem, "denies", denies);
                for (int i = 0; i < denies.Count; i++)
                {
                    string d = denies[i];
                    rules.Add(d.AsSpan().StartsWith('!') ? d : "!" + d);
                }
            }

            definitions.Add(new RoleDefinition(slug, priority, level, [.. inherits], [.. rules]));
        }
    }

    public static ImmutableArray<string> CollectTransitivelyAffectedRoles(
        FrozenDictionary<string, CompiledRole> roles,
        string rootSlug)
    {
        if (string.IsNullOrWhiteSpace(rootSlug))
        {
            return [];
        }

        string normalizedRoot = rootSlug.Trim().ToLowerInvariant();
        if (!roles.ContainsKey(normalizedRoot))
        {
            return [];
        }

        Dictionary<string, List<string>> childrenByParent = new(StringComparer.OrdinalIgnoreCase);
        foreach (CompiledRole role in roles.Values)
        {
            for (int i = 0; i < role.Inherits.Length; i++)
            {
                string parent = role.Inherits[i];
                if (!childrenByParent.TryGetValue(parent, out List<string>? list))
                {
                    list = [];
                    childrenByParent[parent] = list;
                }

                list.Add(role.Slug);
            }
        }

        List<string> result = [];
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> queue = new();

        _ = visited.Add(normalizedRoot);
        queue.Enqueue(normalizedRoot);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            result.Add(current);

            if (childrenByParent.TryGetValue(current, out List<string>? children))
            {
                for (int i = 0; i < children.Count; i++)
                {
                    if (visited.Add(children[i]))
                    {
                        queue.Enqueue(children[i]);
                    }
                }
            }
        }

        return [.. result];
    }

    private static CompiledRole CompileRecursive(
        string slug,
        Dictionary<string, RoleDefinition> bySlug,
        Dictionary<string, CompiledRole> compiled,
        Dictionary<string, int> visitState,
        FrozenSet<string> explicitOnlySet)
    {
        if (compiled.TryGetValue(slug, out CompiledRole? ready))
        {
            return ready;
        }

        if (!bySlug.TryGetValue(slug, out RoleDefinition? def))
        {
            throw new ValidationException($"Referenced parent role '{slug}' does not exist in catalog.");
        }

        if (visitState.TryGetValue(slug, out int state) && state == 1)
        {
            throw new ValidationException($"Cyclic role inheritance detected at '{slug}'.");
        }

        visitState[slug] = 1;

        List<string> mergedRules = [];
        for (int i = 0; i < def.Inherits.Length; i++)
        {
            string parentSlug = def.Inherits[i].Trim().ToLowerInvariant();
            if (string.Equals(parentSlug, def.Slug, StringComparison.OrdinalIgnoreCase))
            {
                throw new ValidationException($"Role '{def.Slug}' cannot inherit from itself.");
            }

            CompiledRole parent = CompileRecursive(parentSlug, bySlug, compiled, visitState, explicitOnlySet);
            for (int r = 0; r < parent.RawEffectiveRules.Length; r++)
            {
                mergedRules.Add(parent.RawEffectiveRules[r]);
            }
        }

        for (int i = 0; i < def.Grants.Length; i++)
        {
            string rule = def.Grants[i].Trim();
            if (rule.Length > 0)
            {
                mergedRules.Add(rule);
            }
        }

        visitState[slug] = 2;

        RbacGrantSet grantSet = RbacGrantSet.Compile(mergedRules, explicitOnlySet);
        CompiledRole result = new(
            def.Slug,
            def.Priority,
            def.Level,
            def.Inherits,
            grantSet,
            [.. mergedRules]);

        compiled[def.Slug] = result;
        return result;
    }

    private static void ParseIniRoles(string rolesText, List<RoleDefinition> target)
    {
        string[] blocks = rolesText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = 0; i < blocks.Length; i++)
        {
            string block = blocks[i];
            int colonIdx = block.IndexOf(':', StringComparison.Ordinal);
            if (colonIdx <= 0)
            {
                throw new ValidationException(
                    $"Invalid INI RBAC role definition '{block}'. Expected 'slug:level=USER,priority=0,grants=...'");
            }

            string slug = block[..colonIdx].Trim().ToLowerInvariant();
            string body = block[(colonIdx + 1)..].Trim();
            if (!RoleDefinition.IsValidSlug(slug))
            {
                throw new ValidationException($"Invalid role slug '{slug}' in '{block}'.");
            }

            PermissionLevel level = PermissionLevel.USER;
            short priority = 0;
            List<string> inherits = [];
            List<string> grants = [];

            if (body.Length > 0)
            {
                string[] pairs = body.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (int p = 0; p < pairs.Length; p++)
                {
                    string pair = pairs[p];
                    int eqIdx = pair.IndexOf('=', StringComparison.Ordinal);
                    if (eqIdx <= 0)
                    {
                        throw new ValidationException($"Invalid property '{pair}' in role '{slug}'. Expected key=value.");
                    }

                    string key = pair[..eqIdx].Trim();
                    string val = pair[(eqIdx + 1)..].Trim();

                    if (string.Equals(key, "level", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!Enum.TryParse(val, ignoreCase: true, out level) ||
                            level == PermissionLevel.NONE ||
                            !Enum.IsDefined(level))
                        {
                            throw new ValidationException($"Invalid PermissionLevel '{val}' on role '{slug}'.");
                        }
                    }
                    else if (string.Equals(key, "priority", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!short.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out priority))
                        {
                            throw new ValidationException($"Invalid priority '{val}' on role '{slug}'.");
                        }
                    }
                    else if (string.Equals(key, "inherits", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (string item in val.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            inherits.Add(item.ToLowerInvariant());
                        }
                    }
                    else if (string.Equals(key, "grants", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(key, "permissions", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (string item in val.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            grants.Add(item);
                        }
                    }
                    else
                    {
                        throw new ValidationException($"Unknown attribute '{key}' in INI role '{slug}'.");
                    }
                }
            }

            target.Add(new RoleDefinition(slug, priority, level, [.. inherits], [.. grants]));
        }
    }

    private static FrozenSet<string> NormalizeExplicitOnly(IEnumerable<string>? explicitOnlyGrants)
    {
        if (explicitOnlyGrants is null)
        {
            return FrozenSet<string>.Empty;
        }

        HashSet<string> set = new(StringComparer.OrdinalIgnoreCase);
        foreach (string item in explicitOnlyGrants)
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                _ = set.Add(item.Trim().ToLowerInvariant());
            }
        }

        return set.Count == 0 ? FrozenSet<string>.Empty : set.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    private static ImmutableArray<string> NormalizeFallbackRoles(
        IEnumerable<string>? fallbackRoles,
        Dictionary<string, CompiledRole> compiled)
    {
        if (fallbackRoles is null)
        {
            return [];
        }

        List<string> list = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in fallbackRoles)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string slug = raw.Trim().ToLowerInvariant();
            if (!compiled.ContainsKey(slug))
            {
                throw new ValidationException($"Fallback role '{slug}' does not exist in compiled RBAC catalog.");
            }

            if (seen.Add(slug))
            {
                list.Add(slug);
            }
        }

        return [.. list];
    }

    private static List<string> ReadOptionalStringArray(JsonElement parent, string name)
    {
        List<string> list = [];
        if (parent.TryGetProperty(name, out JsonElement elem) && elem.ValueKind == JsonValueKind.Array)
        {
            ReadStringArrayInto(elem, name, list);
        }

        return list;
    }

    private static void ReadStringArrayInto(JsonElement arrayElem, string name, List<string> destination)
    {
        foreach (JsonElement item in arrayElem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new ValidationException($"Property '{name}' in RBAC JSON must contain only strings.");
            }

            string? text = item.GetString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                destination.Add(text.Trim());
            }
        }
    }
}
