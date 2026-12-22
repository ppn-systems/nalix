// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>Symbol comparisons shared by the rule groups: identity, attributes, interfaces and base types.</summary>
internal static class SymbolMatching
{
    internal static bool IsSymbol(ISymbol? symbol, ISymbol? target)
    {
        if (symbol is null || target is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(symbol, target))
        {
            return true;
        }

        string s1 = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string s2 = target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (s1 == s2)
        {
            return true;
        }

        return symbol.ToDisplayString() == target.ToDisplayString();
    }

    internal static bool HasAttribute(ISymbol symbol, INamedTypeSymbol? attributeSymbol)
        => attributeSymbol is not null && symbol.GetAttributes().Any(a => IsSymbol(a.AttributeClass, attributeSymbol));

    internal static bool HasAttributeExact(ISymbol symbol, INamedTypeSymbol? attributeSymbol)
    {
        if (attributeSymbol is null)
        {
            return false;
        }

        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the attribute declared on <paramref name="typeSymbol"/> or, failing that, on its nearest base type.
    /// <c>MiddlewareOrderAttribute</c> is inherited and the pipeline reads it with
    /// <c>Attribute.GetCustomAttribute(type, ...)</c>, so a middleware takes its order from its base class.
    /// </summary>
    internal static AttributeData? FindInheritedAttribute(ITypeSymbol typeSymbol, INamedTypeSymbol? attributeSymbol)
    {
        for (ITypeSymbol? current = typeSymbol; current is not null; current = current.BaseType)
        {
            AttributeData? attribute = current.GetAttributes()
                .FirstOrDefault(a => IsSymbol(a.AttributeClass, attributeSymbol));
            if (attribute is not null)
            {
                return attribute;
            }
        }

        return null;
    }

    internal static bool Implements(ITypeSymbol typeSymbol, INamedTypeSymbol? interfaceSymbol)
        => interfaceSymbol is not null && (IsSymbol(typeSymbol, interfaceSymbol)
           || typeSymbol.AllInterfaces.Any(i => IsSymbol(i, interfaceSymbol)));

    internal static bool ImplementsOpenGeneric(ITypeSymbol typeSymbol, INamedTypeSymbol? openGenericInterfaceSymbol)
        => openGenericInterfaceSymbol is not null && typeSymbol.AllInterfaces
            .OfType<INamedTypeSymbol>()
            .Any(i => i.IsGenericType && IsSymbol(i.ConstructedFrom, openGenericInterfaceSymbol));

    internal static bool IsAssignable(ITypeSymbol from, ITypeSymbol? to)
        => to is not null && (IsSymbol(from, to)
           || from.AllInterfaces.Any(i => IsSymbol(i, to))
           || HasBaseType(from, to));

    internal static bool HasBaseType(ITypeSymbol typeSymbol, ITypeSymbol? expectedBase)
    {
        if (expectedBase is null)
        {
            return false;
        }

        ITypeSymbol? current = typeSymbol.BaseType;
        while (current is not null)
        {
            if (IsSymbol(current, expectedBase))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> is <c>NetworkApplicationBuilder</c> or an interface it implements.
    /// Every fluent method of the builder returns <c>INetworkApplicationBuilder</c>, so a chained <c>Build()</c> or
    /// <c>MapHandlers&lt;T&gt;()</c> binds to the interface member, not to the class.
    /// </summary>
    internal static bool IsNetworkApplicationBuilder(INamedTypeSymbol type, INamedTypeSymbol? builderType)
        => builderType is not null
           && (IsSymbol(type, builderType)
               || (type.TypeKind == TypeKind.Interface && builderType.AllInterfaces.Any(i => IsSymbol(i, type))));
}
