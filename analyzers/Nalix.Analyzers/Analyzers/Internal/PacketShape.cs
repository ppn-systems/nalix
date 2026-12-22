// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>Reads a packet type from its symbols: its <c>PacketBase&lt;T&gt;</c> ancestry and its static opcode.</summary>
internal static class PacketShape
{
    internal static bool InheritsPacketBase(INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        INamedTypeSymbol? current = typeSymbol.BaseType;
        while (current is not null)
        {
            if (current.IsGenericType && SymbolMatching.IsSymbol(current.ConstructedFrom, symbols.PacketBaseType))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    internal static bool TryGetPacketStaticOpCode(
        INamedTypeSymbol typeSymbol,
        System.Threading.CancellationToken cancellationToken,
        out ushort staticOpCode,
        out Location? location)
    {
        staticOpCode = default;
        IPropertySymbol? prop = typeSymbol.GetMembers("StaticOpCode")
            .OfType<IPropertySymbol>()
            .FirstOrDefault(static p => p.IsStatic);

        location = prop?.Locations.FirstOrDefault(static l => l.IsInSource)
            ?? typeSymbol.Locations.FirstOrDefault(static l => l.IsInSource);

        if (prop is null)
        {
            return false;
        }

        foreach (SyntaxReference syntaxRef in prop.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax(cancellationToken) is not PropertyDeclarationSyntax propSyntax)
            {
                continue;
            }

            ExpressionSyntax? expr = propSyntax.ExpressionBody?.Expression ?? propSyntax.Initializer?.Value;
            if (expr is null && propSyntax.AccessorList is not null)
            {
                AccessorDeclarationSyntax? getter = propSyntax.AccessorList.Accessors
                    .FirstOrDefault(static a => a.Keyword.ValueText == "get");
                expr = getter?.ExpressionBody?.Expression
                    ?? getter?.Body?.Statements.OfType<ReturnStatementSyntax>().FirstOrDefault()?.Expression;
            }

            if (expr is not null && TryEvaluateStaticOpCodeExpression(expr, typeSymbol, out staticOpCode))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryEvaluateStaticOpCodeExpression(
        ExpressionSyntax expr,
        INamedTypeSymbol containingType,
        out ushort staticOpCode)
    {
        switch (expr)
        {
            case LiteralExpressionSyntax literal:
                return TryConvertConstantToUShort(literal.Token.Value, out staticOpCode);

            case ParenthesizedExpressionSyntax parenthesized:
                return TryEvaluateStaticOpCodeExpression(parenthesized.Expression, containingType, out staticOpCode);

            case CastExpressionSyntax cast:
                return TryEvaluateStaticOpCodeExpression(cast.Expression, containingType, out staticOpCode);

            case IdentifierNameSyntax id:
                for (INamedTypeSymbol? current = containingType; current is not null; current = current.BaseType)
                {
                    IFieldSymbol? constField = current.GetMembers(id.Identifier.ValueText)
                        .OfType<IFieldSymbol>()
                        .FirstOrDefault(static f => f.HasConstantValue);
                    if (constField is not null && TryConvertConstantToUShort(constField.ConstantValue, out staticOpCode))
                    {
                        return true;
                    }
                }
                break;

            default:
                break;
        }

        staticOpCode = default;
        return false;
    }

    private static bool TryConvertConstantToUShort(object? value, out ushort staticOpCode)
    {
        switch (value)
        {
            case ushort u:
                staticOpCode = u;
                return true;
            case int i and >= 0 and <= ushort.MaxValue:
                staticOpCode = (ushort)i;
                return true;
            case short s and >= 0:
                staticOpCode = (ushort)s;
                return true;
            case byte b:
                staticOpCode = b;
                return true;
            case uint ui and <= ushort.MaxValue:
                staticOpCode = (ushort)ui;
                return true;
            case long l and >= 0 and <= ushort.MaxValue:
                staticOpCode = (ushort)l;
                return true;
            case ulong ul and <= ushort.MaxValue:
                staticOpCode = (ushort)ul;
                return true;
            default:
                staticOpCode = default;
                return false;
        }
    }
}
