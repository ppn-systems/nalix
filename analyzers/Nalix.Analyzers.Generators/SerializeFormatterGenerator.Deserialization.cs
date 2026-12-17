// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

public sealed partial class SerializeFormatterGenerator
{
    private static string GenerateObjectInitializerDeserializeBody(
        string typeName,
        bool isClass,
        List<ISymbol> members,
        FormatterFieldRegistry fieldRegistry)
    {
        StringBuilder sb = new();
        if (isClass)
        {
            _ = sb.AppendLine("        if (reader.IsFailed) return null!;");
        }
        _ = sb.AppendLine($"        if (!FormatterProvider.EnterReadDepth(ref reader)) return {(isClass ? "null!" : "default")};");
        _ = sb.AppendLine("        try");
        _ = sb.AppendLine("        {");

        List<(ISymbol Member, string LocalName)> readLocals = new(members.Count);
        for (int i = 0; i < members.Count; i++)
        {
            ISymbol m = members[i];
            if (!IsReadableForAssignment(m, includeInitOnly: true))
            {
                // Serialize writes this member; consume its bytes so the members after it stay in sync.
                _ = sb.AppendLine($"            _ = {GenerateReadExpression(GetSymbolType(m), fieldRegistry)};");
                continue;
            }

            string localName = $"_m{i}_{m.Name}";
            string readExpr = GenerateReadExpression(GetSymbolType(m), fieldRegistry);
            _ = sb.AppendLine($"            {GetTypeName(GetSymbolType(m))} {localName} = {readExpr};");
            readLocals.Add((m, localName));
        }

        AppendFailedReadGuard(sb, isClass);
        _ = sb.AppendLine($"            return new {typeName}");
        _ = sb.AppendLine("            {");
        foreach ((ISymbol m, string localName) in readLocals)
        {
            _ = sb.AppendLine($"                {SerializationMember.AccessName(m)} = {localName},");
        }
        _ = sb.AppendLine("            };");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        finally");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            FormatterProvider.ExitReadDepth();");
        _ = sb.AppendLine("        }");
        return sb.ToString();
    }

    private static string GeneratePositionalDeserializeBody(
        string typeName,
        bool isClass,
        List<ISymbol> members,
        IMethodSymbol ctor,
        FormatterFieldRegistry fieldRegistry)
    {
        StringBuilder sb = new();
        if (isClass)
        {
            _ = sb.AppendLine("        if (reader.IsFailed) return null!;");
        }
        _ = sb.AppendLine($"        if (!FormatterProvider.EnterReadDepth(ref reader)) return {(isClass ? "null!" : "default")};");
        _ = sb.AppendLine("        try");
        _ = sb.AppendLine("        {");

        Dictionary<string, string> memberValuesByName = new(StringComparer.OrdinalIgnoreCase);
        List<(ISymbol Member, string LocalName)> extraInitMembers = [];

        for (int i = 0; i < members.Count; i++)
        {
            ISymbol m = members[i];
            string localName = $"_m{i}_{m.Name}";
            string readExpr = GenerateReadExpression(GetSymbolType(m), fieldRegistry);
            _ = sb.AppendLine($"            {GetTypeName(GetSymbolType(m))} {localName} = {readExpr};");
            memberValuesByName[m.Name] = localName;

            bool isCtorParam = ctor.Parameters.Any(p => string.Equals(p.Name, m.Name, StringComparison.OrdinalIgnoreCase));
            if (!isCtorParam && IsReadableForAssignment(m, includeInitOnly: true))
            {
                extraInitMembers.Add((m, localName));
            }
        }

        string ctorArgs = string.Join(", ", ctor.Parameters.Select(p =>
            memberValuesByName.TryGetValue(p.Name, out string? local) ? local : "default!"));

        AppendFailedReadGuard(sb, isClass);

        if (extraInitMembers.Count == 0)
        {
            _ = sb.AppendLine($"            return new {typeName}({ctorArgs});");
        }
        else
        {
            _ = sb.AppendLine($"            return new {typeName}({ctorArgs})");
            _ = sb.AppendLine("            {");
            foreach ((ISymbol m, string localName) in extraInitMembers)
            {
                _ = sb.AppendLine($"                {SerializationMember.AccessName(m)} = {localName},");
            }
            _ = sb.AppendLine("            };");
        }

        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        finally");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            FormatterProvider.ExitReadDepth();");
        _ = sb.AppendLine("        }");
        return sb.ToString();
    }

    // A truncated or malformed payload leaves the reader failed and the locals at default values; return before the
    // constructor or init accessors run, so validation in user code cannot throw out of a failed read.
    private static void AppendFailedReadGuard(StringBuilder sb, bool isClass)
        => _ = sb.AppendLine($"            if (reader.IsFailed) return {(isClass ? "null!" : "default")};");

    private static string IndentLines(string text, int spaces)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string pad = new(' ', spaces);
        StringBuilder sb = new(text.Length + 64);
        string[] lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (i == lines.Length - 1 && line.Length == 0)
            {
                continue;
            }
            if (line.Length > 0)
            {
                _ = sb.Append(pad);
            }
            _ = sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static bool IsInitOnlyOrRequired(ISymbol member) =>
        member is IPropertySymbol prop &&
        (prop.IsRequired || (prop.SetMethod is { IsInitOnly: true }));

    private static bool IsReadableForAssignment(ISymbol member, bool includeInitOnly)
    {
        if (member is IFieldSymbol field)
        {
            return !field.IsReadOnly && !field.IsConst;
        }

        if (member is IPropertySymbol prop)
        {
            if (prop.SetMethod is null)
            {
                return false;
            }

            if (prop.SetMethod.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                return false;
            }

            return includeInitOnly || !prop.SetMethod.IsInitOnly;
        }

        return false;
    }

    private static bool HasAccessibleParameterlessConstructor(INamedTypeSymbol symbol)
    {
        if (!symbol.IsReferenceType)
        {
            // Structs always have an implicit default value/parameterless constructor unless explicitly inaccessible.
            return true;
        }

        return symbol.InstanceConstructors.Any(static c =>
            c.Parameters.Length == 0 &&
            c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);
    }

    private static IMethodSymbol? FindMatchingPositionalConstructor(INamedTypeSymbol symbol, List<ISymbol> members)
    {
        HashSet<string> memberNames = new(members.Select(static m => m.Name), StringComparer.OrdinalIgnoreCase);

        IMethodSymbol? best = null;
        foreach (IMethodSymbol ctor in symbol.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) ||
                ctor.Parameters.Length == 0)
            {
                continue;
            }

            // Skip copy constructor on records: single parameter of the record's own type.
            if (symbol.IsRecord && ctor.Parameters.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, symbol))
            {
                continue;
            }

            if (ctor.Parameters.All(p => memberNames.Contains(p.Name)))
            {
                if (best is null || ctor.Parameters.Length > best.Parameters.Length)
                {
                    best = ctor;
                }
            }
        }

        return best;
    }

    private static bool HasStaticCreateMethod(ITypeSymbol type)
    {
        ITypeSymbol? current = type;
        while (current is not null && current.SpecialType == SpecialType.None)
        {
            bool hasCreate = current.GetMembers()
                .OfType<IMethodSymbol>()
                .Any(m => m is { Name: "Create", IsStatic: true, Parameters.Length: 0, DeclaredAccessibility: Accessibility.Public or Accessibility.Internal });
            if (hasCreate)
            {
                return true;
            }

            current = current.BaseType;
        }
        return false;
    }
}
