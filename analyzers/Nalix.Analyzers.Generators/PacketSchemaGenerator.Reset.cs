// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

public sealed partial class PacketSchemaGenerator
{
    private static bool IMPLEMENTSI_PACKET(INamedTypeSymbol type) => type.AllInterfaces.Any(i => i.Name == KnownNames.IPacketInterfaceName);

    private static bool IS_PARTIAL(ITypeSymbol type)
    {
        foreach (SyntaxReference syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax() is ClassDeclarationSyntax cds && cds.Modifiers.Any(m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword)))
            {
                return true;
            }
        }
        return false;
    }

    private static ITypeSymbol GET_MEMBER_TYPE(ISymbol member) => member switch
    {
        IPropertySymbol p => p.Type,
        IFieldSymbol f => f.Type,
        _ => throw new InvalidOperationException($"Unexpected member kind: {member.Kind}")
    };

    private static List<ISymbol> RESOLVE_RESET_MEMBERS(ITypeSymbol type, List<ISymbol> serializedMembers)
    {
        List<ISymbol> result = new(serializedMembers.Count + 4);
        HashSet<string> seenNames = new(StringComparer.Ordinal);

        foreach (ISymbol member in serializedMembers)
        {
            if (member is IPropertySymbol { IsReadOnly: true } or IPropertySymbol { SetMethod.IsInitOnly: true } or IFieldSymbol { IsReadOnly: true })
            {
                continue;
            }

            if (member.Name is "Header" or "_header")
            {
                continue;
            }

            // The packet's partial cannot assign a base type's private field or a property whose setter is private
            // there (CS0122, CS0272), as the loop below already knows for members that are not serialized.
            if (!SymbolEqualityComparer.Default.Equals(member.ContainingType, type) &&
                (member.DeclaredAccessibility == Accessibility.Private ||
                 member is IPropertySymbol { SetMethod.DeclaredAccessibility: Accessibility.Private }))
            {
                continue;
            }

            if (HAS_SKIP_CLEAN_OR_INJECT(member))
            {
                continue;
            }

            if (seenNames.Add(member.Name))
            {
                result.Add(member);
            }
        }

        // Also include non-serialized mutable members (e.g. [SerializeIgnore] fields/auto-properties)
        // declared in the packet hierarchy down to PacketBase/FrameBase, unless marked [SkipClean] or [Inject].
        List<ISymbol> extraMembers = new();
        ITypeSymbol? current = type;
        while (current is not null
               && current.SpecialType == SpecialType.None
               && current.Name != KnownNames.PacketBaseName
               && current.Name != "FrameBase")
        {
            ImmutableArray<ISymbol> levelMembers = current.GetMembers();
            bool isTargetType = SymbolEqualityComparer.Default.Equals(current, type);

            foreach (ISymbol member in levelMembers)
            {
                if (member.IsStatic || member.IsImplicitlyDeclared || seenNames.Contains(member.Name))
                {
                    continue;
                }

                if (!isTargetType && member.DeclaredAccessibility == Accessibility.Private)
                {
                    continue;
                }

                if (HAS_SKIP_CLEAN_OR_INJECT(member))
                {
                    continue;
                }

                if (member is IPropertySymbol prop)
                {
                    if (prop.IsReadOnly
                        || prop.IsIndexer
                        || prop.SetMethod is null
                        || prop.SetMethod.IsInitOnly
                        || (!isTargetType && prop.SetMethod.DeclaredAccessibility == Accessibility.Private))
                    {
                        continue;
                    }

                    bool isAutoProperty = levelMembers
                        .OfType<IFieldSymbol>()
                        .Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, prop));
                    if (!isAutoProperty)
                    {
                        continue;
                    }

                    if (seenNames.Add(prop.Name))
                    {
                        extraMembers.Add(prop);
                    }
                }
                else if (member is IFieldSymbol field)
                {
                    if (field.IsReadOnly || field.IsConst)
                    {
                        continue;
                    }

                    bool wrappedByResetProperty = levelMembers
                        .OfType<IPropertySymbol>()
                        .Any(p => seenNames.Contains(p.Name)
                                  && SymbolEqualityComparer.Default.Equals(p.Type, field.Type)
                                  && !levelMembers.OfType<IFieldSymbol>().Any(bf => SymbolEqualityComparer.Default.Equals(bf.AssociatedSymbol, p)));
                    if (wrappedByResetProperty)
                    {
                        continue;
                    }

                    if (seenNames.Add(field.Name))
                    {
                        extraMembers.Add(field);
                    }
                }
            }

            current = current.BaseType;
        }

        result.AddRange(extraMembers);
        return result;
    }

    private static bool HAS_SKIP_CLEAN_OR_INJECT(ISymbol member)
    {
        foreach (AttributeData attr in member.GetAttributes())
        {
            string? name = attr.AttributeClass?.Name;
            if (name is KnownNames.SkipCleanName or "SkipCleanAttribute" or "Inject" or KnownNames.InjectableAttributeName or "InjectAttribute")
            {
                return true;
            }
        }

        return false;
    }

    private static string BUILD_RESET_STATEMENT(ITypeSymbol type, string memberName)
    {
        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            string def = named.OriginalDefinition.ToDisplayString();
            string fullType = GET_CONSTRUCTIBLE_COLLECTION_TYPE_NAME(named);
            if (def is "System.Collections.Generic.List<T>" or
                "System.Collections.Generic.HashSet<T>" or
                "System.Collections.Generic.Queue<T>" or
                "System.Collections.Generic.Stack<T>" or
                "System.Collections.Generic.Dictionary<TKey, TValue>")
            {
                return $"        this.{memberName} ??= new {fullType}();\n        this.{memberName}.Clear();";
            }
        }

        string resetValue = GET_RESET_VALUE(type);
        return $"        this.{memberName} = {resetValue};";
    }

    private static string GET_RESET_VALUE(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String)
        {
            return "string.Empty";
        }

        if (type is IArrayTypeSymbol arrayType)
        {
            return $"global::System.Array.Empty<{arrayType.ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()";
        }

        if (type is INamedTypeSymbol named && named.IsGenericType)
        {
            string def = named.OriginalDefinition.ToDisplayString();
            string fullType = GET_CONSTRUCTIBLE_COLLECTION_TYPE_NAME(named);
            if (def is "System.Collections.Generic.List<T>" or "System.Collections.Generic.HashSet<T>" or "System.Collections.Generic.Queue<T>" or "System.Collections.Generic.Stack<T>" or "System.Collections.Generic.Dictionary<TKey, TValue>")
            {
                return $"new {fullType}()";
            }
        }

        if (type.IsReferenceType)
        {
            return "null!";
        }

        return "default";
    }

    private static string GET_FULL_TYPE_NAME(ITypeSymbol type)
        => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions |
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier));

    private static string GET_CONSTRUCTIBLE_COLLECTION_TYPE_NAME(INamedTypeSymbol type)
    {
        string def = type.OriginalDefinition.ToDisplayString();
        string arg0 = GET_FULL_TYPE_NAME(type.TypeArguments[0]);

        return def switch
        {
            "System.Collections.Generic.List<T>" => $"global::System.Collections.Generic.List<{arg0}>",
            "System.Collections.Generic.HashSet<T>" => $"global::System.Collections.Generic.HashSet<{arg0}>",
            "System.Collections.Generic.Queue<T>" => $"global::System.Collections.Generic.Queue<{arg0}>",
            "System.Collections.Generic.Stack<T>" => $"global::System.Collections.Generic.Stack<{arg0}>",
            "System.Collections.Generic.Dictionary<TKey, TValue>" => $"global::System.Collections.Generic.Dictionary<{arg0}, {GET_FULL_TYPE_NAME(type.TypeArguments[1])}>",
            _ => GET_FULL_TYPE_NAME(type)
        };
    }
}
