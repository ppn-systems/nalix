// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nalix.Analyzers.CodeFixes;

/// <summary>
/// Hands out free <c>SerializeOrder</c> values. One allocator serves every member fixed in one pass, so a
/// Fix All never gives two members the same order: an order it hands out counts as used for the type, its
/// base types and its derived types, just like the orders already declared there.
/// </summary>
internal sealed class SerializeOrderAllocator(INamedTypeSymbol serializeOrderAttribute)
{
    public const string SerializeOrderAttributeMetadataName = "Nalix.Abstractions.Serialization.SerializeOrderAttribute";

    private readonly List<(INamedTypeSymbol Type, int Order)> _assigned = [];

    public int Next(INamedTypeSymbol type)
    {
        // Match the analyzer: orders are unique across all partial declarations and the base type chain.
        HashSet<int> usedOrders = [];
        for (INamedTypeSymbol? current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (AttributeData attribute in current.GetMembers().SelectMany(static sibling => sibling.GetAttributes()))
            {
                if (this.TryGetOrder(attribute, out int order))
                {
                    _ = usedOrders.Add(order);
                }
            }
        }

        foreach ((INamedTypeSymbol assignedType, int assignedOrder) in _assigned)
        {
            if (InSameHierarchy(assignedType, type))
            {
                _ = usedOrders.Add(assignedOrder);
            }
        }

        int nextOrder = 0;
        while (usedOrders.Contains(nextOrder))
        {
            nextOrder++;
        }

        _assigned.Add((type, nextOrder));
        return nextOrder;
    }

    /// <summary>Records an order kept as is, so later allocations in the same hierarchy avoid it.</summary>
    public bool TryKeep(INamedTypeSymbol type, int order)
    {
        foreach ((INamedTypeSymbol keptType, int keptOrder) in _assigned)
        {
            if (keptOrder == order && InSameHierarchy(keptType, type))
            {
                return false;
            }
        }

        _assigned.Add((type, order));
        return true;
    }

    public bool TryGetOrder(AttributeData attribute, out int order)
    {
        order = 0;
        if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, serializeOrderAttribute)
            || attribute.ConstructorArguments.Length != 1)
        {
            return false;
        }

        switch (attribute.ConstructorArguments[0].Value)
        {
            case int intValue:
                order = intValue;
                return true;
            case byte byteValue:
                order = byteValue;
                return true;
            case short shortValue:
                order = shortValue;
                return true;
            default:
                return false;
        }
    }

    public static MemberDeclarationSyntax? FindMember(SyntaxNode root, Diagnostic diagnostic)
    {
        SyntaxNode node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        MemberDeclarationSyntax? member = node.FirstAncestorOrSelf<PropertyDeclarationSyntax>();
        return member ?? node.FirstAncestorOrSelf<FieldDeclarationSyntax>();
    }

    public static AttributeArgumentListSyntax CreateArgumentList(int order)
        => SyntaxFactory.AttributeArgumentList(
            SyntaxFactory.SingletonSeparatedList(
                SyntaxFactory.AttributeArgument(
                    SyntaxFactory.LiteralExpression(
                        SyntaxKind.NumericLiteralExpression,
                        SyntaxFactory.Literal(order)))));

    private static bool InSameHierarchy(INamedTypeSymbol left, INamedTypeSymbol right)
        => InheritsOrEquals(left, right) || InheritsOrEquals(right, left);

    private static bool InheritsOrEquals(INamedTypeSymbol type, INamedTypeSymbol candidateBase)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, candidateBase))
            {
                return true;
            }
        }

        return false;
    }
}
