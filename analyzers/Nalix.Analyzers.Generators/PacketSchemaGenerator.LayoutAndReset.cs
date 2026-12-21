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
    private static bool IS_UNMANAGED_STRUCT(INamedTypeSymbol type)
    {
        // Roslyn does not expose IsUnmanaged directly; we approximate by checking
        // that every instance field is itself a fixed-size type (no reference types).
        foreach (IFieldSymbol field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic)
            {
                continue;
            }

            if (field.Type.IsReferenceType)
            {
                return false;
            }

            if (GET_FIXED_SIZE(field.Type, layout: true) == 0)
            {
                return false;
            }
        }
        return true;
    }

    private static int COMPUTE_STRUCT_FIELD_SUM(INamedTypeSymbol type)
    {
        if (type.AllInterfaces.Any(i => i.Name == KnownNames.IFixedSizeSerializableName))
        {
            IFieldSymbol? sizeConst = type.GetMembers("Size").OfType<IFieldSymbol>().FirstOrDefault(f => f.IsConst && f.ConstantValue is int);
            if (sizeConst?.ConstantValue is int constSize && constSize > 0)
            {
                return constSize;
            }
        }

        GET_STRUCT_LAYOUT_INFO(type, out int layoutKind, out int pack, out int explicitSize);

        // LayoutKind.Auto lets the runtime reorder fields, so the sequential walk below would not match the struct
        // the formatter writes raw. Return 0 so the size is taken from Unsafe.SizeOf<T>() at run time.
        if (layoutKind == 3)
        {
            return 0;
        }

        int effectivePack = pack > 0 ? pack : 8;

        int offset = 0;
        int maxAlign = 1;
        bool hasExplicitFieldOffset = layoutKind == 2;

        foreach (IFieldSymbol field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsStatic)
            {
                continue;
            }

            int s = GET_FIXED_SIZE(field.Type, layout: true);
            if (s == 0 || HAS_RUNTIME_ONLY_ALIGNMENT(field.Type))
            {
                return 0; // safety: unknown field size or alignment → cannot determine size
            }

            int align = Math.Min(effectivePack, GET_STRUCT_ALIGNMENT(field.Type));
            if (align > maxAlign)
            {
                maxAlign = align;
            }

            if (TRY_GET_FIELD_OFFSET(field, out int fieldOffset) || hasExplicitFieldOffset)
            {
                int end = fieldOffset + s;
                if (end > offset)
                {
                    offset = end;
                }
            }
            else
            {
                offset = (offset + align - 1) & ~(align - 1);
                offset += s;
            }
        }

        if (offset == 0)
        {
            return explicitSize > 0 ? explicitSize : 1;
        }

        int total = (offset + maxAlign - 1) & ~(maxAlign - 1);
        return explicitSize > total ? explicitSize : total;
    }

    // Half, Int128 and UInt128 have a known size but their alignment cannot be read from source: reference assemblies
    // hide their fields behind a placeholder, and Int128's alignment depends on the platform. A struct holding one
    // is sized at run time.
    private static bool HAS_RUNTIME_ONLY_ALIGNMENT(ITypeSymbol type)
        => type is INamedTypeSymbol { TypeKind: TypeKind.Struct } named
        && named.ContainingNamespace?.ToDisplayString() == "System"
        && named.Name is "Half" or "Int128" or "UInt128";

    private static int GET_STRUCT_ALIGNMENT(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            return GET_STRUCT_ALIGNMENT(((INamedTypeSymbol)type).EnumUnderlyingType!);
        }

#pragma warning disable IDE0010 // Add missing cases
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
                return 1;
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Char:
                return 2;
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Single:
                return 4;
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Double:
            case SpecialType.System_DateTime:
            case SpecialType.System_Decimal:
                return 8;
            default:
                break;
        }
#pragma warning restore IDE0010 // Add missing cases

        if (type is not INamedTypeSymbol named)
        {
            return 1;
        }

        switch (named.Name)
        {
            case KnownNames.GuidName:
            case KnownNames.DateOnlyName:
                return 4;
            case KnownNames.TimeSpanName:
            case KnownNames.TimeOnlyName:
            case KnownNames.DateTimeOffsetName:
                return 8;
            default:
                break;
        }

        if (named.TypeKind == TypeKind.Struct)
        {
            GET_STRUCT_LAYOUT_INFO(named, out _, out int pack, out _);
            int effectivePack = pack > 0 ? pack : 8;
            int maxAlign = 1;
            foreach (IFieldSymbol field in named.GetMembers().OfType<IFieldSymbol>())
            {
                if (field.IsStatic)
                {
                    continue;
                }

                int align = Math.Min(effectivePack, GET_STRUCT_ALIGNMENT(field.Type));
                if (align > maxAlign)
                {
                    maxAlign = align;
                }
            }
            return maxAlign;
        }

        return 1;
    }

    private static void GET_STRUCT_LAYOUT_INFO(INamedTypeSymbol type, out int layoutKind, out int pack, out int explicitSize)
    {
        layoutKind = 0; // Sequential
        pack = 0;
        explicitSize = 0;

        foreach (AttributeData attr in type.GetAttributes())
        {
            if (attr.AttributeClass?.Name is "StructLayoutAttribute" or "StructLayout")
            {
                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is not null)
                {
                    layoutKind = Convert.ToInt32(attr.ConstructorArguments[0].Value);
                }

                foreach (KeyValuePair<string, TypedConstant> namedArg in attr.NamedArguments)
                {
                    if (namedArg.Key == "Pack" && namedArg.Value.Value is int p)
                    {
                        pack = p;
                    }
                    else if (namedArg.Key == "Size" && namedArg.Value.Value is int sz)
                    {
                        explicitSize = sz;
                    }
                }
                break;
            }
        }
    }

    private static bool TRY_GET_FIELD_OFFSET(IFieldSymbol field, out int offset)
    {
        foreach (AttributeData attr in field.GetAttributes())
        {
            if (attr.AttributeClass?.Name is "FieldOffsetAttribute" or "FieldOffset")
            {
                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int off)
                {
                    offset = off;
                    return true;
                }
            }
        }

        offset = 0;
        return false;
    }

    private static int GET_FIXED_SIZE_FROM_ATTRIBUTE(INamedTypeSymbol type)
    {
        foreach (AttributeData attr in type.GetAttributes())
        {
            if (attr.AttributeClass?.Name == KnownNames.SerializeDynamicSizeAttributeName)
            {
                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int size)
                {
                    return size;
                }
            }
        }
        return 0;
    }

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
