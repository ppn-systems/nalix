// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for <c>ResetForPool()</c>: it calls the base method and resets every mutable member.</summary>
internal static class PooledResetRules
{
    internal static void AnalyzeResetForPool(
        SyntaxNodeAnalysisContext context,
        MethodDeclarationSyntax methodDeclaration,
        IMethodSymbol methodSymbol,
        SymbolSet symbols)
    {
        if (methodDeclaration.Identifier.ValueText != "ResetForPool"
            || methodDeclaration.ParameterList.Parameters.Count != 0
            || methodSymbol.ContainingType is not INamedTypeSymbol containingType)
        {
            return;
        }

        if (!PacketShape.InheritsPacketBase(containingType, symbols))
        {
            // Any other pooled type: the same completeness check, under its own rule.
            if (symbols.PoolableInterface is { } poolable && ImplementsInterface(containingType, poolable))
            {
                AnalyzeResetForPoolCompleteness(
                    context, methodDeclaration, containingType, symbols, DiagnosticDescriptors.PoolableResetForPoolMissingMemberReset);
            }

            return;
        }

        if (!methodSymbol.IsOverride)
        {
            return;
        }

        bool callsBaseReset = methodDeclaration.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Any(invocation =>
                invocation.Expression is MemberAccessExpressionSyntax
                {
                    Expression: BaseExpressionSyntax,
                    Name.Identifier.ValueText: "ResetForPool"
                });

        if (!callsBaseReset)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.ResetForPoolShouldCallBase,
                methodDeclaration.Identifier.GetLocation(),
                containingType.Name));
        }

        AnalyzeResetForPoolCompleteness(
            context, methodDeclaration, containingType, symbols, DiagnosticDescriptors.PacketResetForPoolMissingMemberReset);
    }

    private static bool ImplementsInterface(INamedTypeSymbol type, INamedTypeSymbol @interface)
    {
        foreach (INamedTypeSymbol implemented in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(implemented, @interface))
            {
                return true;
            }
        }

        return false;
    }

    private static void AnalyzeResetForPoolCompleteness(
        SyntaxNodeAnalysisContext context,
        MethodDeclarationSyntax methodDeclaration,
        INamedTypeSymbol containingType,
        SymbolSet symbols,
        DiagnosticDescriptor descriptor)
    {
        ImmutableArray<ISymbol> declaredMembers = containingType.GetMembers();
        List<ISymbol> mutableMembers = [];

        // The field behind IPoolStateTracked.PoolState is owned by the pool (0 = rented, 1 = pooled) and must
        // never be reset by the type itself, otherwise the double-return guard is defeated.
        HashSet<string> poolStateFields = CollectPoolStateFieldNames(containingType, context.CancellationToken);

        foreach (ISymbol member in declaredMembers)
        {
            if (member.IsStatic || member.IsImplicitlyDeclared)
            {
                continue;
            }

            if (HasSkipCleanOrInject(member, symbols))
            {
                continue;
            }

            if (member is IPropertySymbol prop)
            {
                if (prop.IsReadOnly || prop.IsIndexer || prop.SetMethod is null || prop.SetMethod.IsInitOnly)
                {
                    continue;
                }

                bool isAutoProperty = declaredMembers
                    .OfType<IFieldSymbol>()
                    .Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, prop));
                if (!isAutoProperty)
                {
                    continue;
                }

                mutableMembers.Add(prop);
            }
            else if (member is IFieldSymbol field)
            {
                if (field.IsReadOnly || field.IsConst)
                {
                    continue;
                }

                if (poolStateFields.Contains(field.Name))
                {
                    continue;
                }

                mutableMembers.Add(field);
            }
        }

        if (mutableMembers.Count == 0)
        {
            return;
        }

        HashSet<string> touchedNames = new(StringComparer.Ordinal);
        CollectTouchedMemberNames(methodDeclaration, containingType, touchedNames, context.CancellationToken, depth: 0);

        // IPoolRentable.OnRent() runs on every rent, so a member it initializes cannot carry over either.
        foreach (ISymbol onRent in containingType.GetMembers("OnRent"))
        {
            foreach (SyntaxReference reference in onRent.DeclaringSyntaxReferences)
            {
                CollectTouchedMemberNames(
                    reference.GetSyntax(context.CancellationToken), containingType, touchedNames, context.CancellationToken, depth: 0);
            }
        }

        foreach (ISymbol member in mutableMembers)
        {
            if (!touchedNames.Contains(member.Name))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    descriptor,
                    methodDeclaration.Identifier.GetLocation(),
                    containingType.Name,
                    member.Name));
            }
        }
    }

    private static HashSet<string> CollectPoolStateFieldNames(INamedTypeSymbol containingType, System.Threading.CancellationToken cancellationToken)
    {
        HashSet<string> names = new(StringComparer.Ordinal);

        foreach (ISymbol member in containingType.GetMembers())
        {
            if (member is not IPropertySymbol { RefKind: not RefKind.None } property)
            {
                continue;
            }

            bool implementsPoolState = property.ExplicitInterfaceImplementations.Any(static p => p.ContainingType?.Name == "IPoolStateTracked")
                || (property.Name == "PoolState" && containingType.AllInterfaces.Any(static i => i.Name == "IPoolStateTracked"));
            if (!implementsPoolState)
            {
                continue;
            }

            foreach (SyntaxReference reference in property.DeclaringSyntaxReferences)
            {
                foreach (RefExpressionSyntax refExpression in reference.GetSyntax(cancellationToken).DescendantNodesAndSelf().OfType<RefExpressionSyntax>())
                {
                    if (TryExtractInstanceMemberName(refExpression.Expression, out string? fieldName))
                    {
                        _ = names.Add(fieldName!);
                    }
                }
            }
        }

        return names;
    }

    private static void CollectTouchedMemberNames(
        SyntaxNode root,
        INamedTypeSymbol containingType,
        HashSet<string> touchedNames,
        System.Threading.CancellationToken cancellationToken,
        int depth)
    {
        foreach (SyntaxNode node in root.DescendantNodes())
        {
            switch (node)
            {
                case AssignmentExpressionSyntax assignment:
                    if (TryExtractInstanceMemberName(assignment.Left, out string? assignedName))
                    {
                        _ = touchedNames.Add(assignedName!);
                    }
                    break;

                case PrefixUnaryExpressionSyntax prefixUnary:
                    if (TryExtractInstanceMemberName(prefixUnary.Operand, out string? prefixName))
                    {
                        _ = touchedNames.Add(prefixName!);
                    }
                    break;

                case PostfixUnaryExpressionSyntax postfixUnary:
                    if (TryExtractInstanceMemberName(postfixUnary.Operand, out string? postfixName))
                    {
                        _ = touchedNames.Add(postfixName!);
                    }
                    break;

                case ArgumentSyntax argument:
                    if (TryExtractInstanceMemberName(argument.Expression, out string? argMemberName))
                    {
                        _ = touchedNames.Add(argMemberName!);
                    }
                    break;

                case InvocationExpressionSyntax invocation:
                    if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
                    {
                        if (TryExtractInstanceMemberName(memberAccess.Expression, out string? targetMemberName))
                        {
                            _ = touchedNames.Add(targetMemberName!);
                        }
                        else if (depth < 2
                                 && memberAccess.Expression is ThisExpressionSyntax
                                 && memberAccess.Name.Identifier.ValueText != "ResetForPool")
                        {
                            CollectHelperMethodTouchedNames(
                                containingType,
                                memberAccess.Name.Identifier.ValueText,
                                touchedNames,
                                cancellationToken,
                                depth + 1);
                        }
                    }
                    else if (depth < 2
                             && invocation.Expression is IdentifierNameSyntax helperId
                             && helperId.Identifier.ValueText != "ResetForPool")
                    {
                        CollectHelperMethodTouchedNames(
                            containingType,
                            helperId.Identifier.ValueText,
                            touchedNames,
                            cancellationToken,
                            depth + 1);
                    }
                    break;

                case ConditionalAccessExpressionSyntax conditionalAccess:
                    if (TryExtractInstanceMemberName(conditionalAccess.Expression, out string? condTargetName))
                    {
                        _ = touchedNames.Add(condTargetName!);
                    }
                    break;

                default:
                    break;
            }
        }
    }

    private static void CollectHelperMethodTouchedNames(
        INamedTypeSymbol containingType,
        string methodName,
        HashSet<string> touchedNames,
        System.Threading.CancellationToken cancellationToken,
        int depth)
    {
        foreach (IMethodSymbol method in containingType.GetMembers(methodName).OfType<IMethodSymbol>())
        {
            foreach (SyntaxReference syntaxRef in method.DeclaringSyntaxReferences)
            {
                SyntaxNode syntax = syntaxRef.GetSyntax(cancellationToken);
                CollectTouchedMemberNames(syntax, containingType, touchedNames, cancellationToken, depth);
            }
        }
    }

    private static bool TryExtractInstanceMemberName(ExpressionSyntax expression, out string? memberName)
    {
        switch (expression)
        {
            case IdentifierNameSyntax id:
                memberName = id.Identifier.ValueText;
                return true;

            case MemberAccessExpressionSyntax
            {
                Expression: ThisExpressionSyntax,
                Name.Identifier.ValueText: var thisMemberName
            }:
                memberName = thisMemberName;
                return true;

            default:
                memberName = null;
                return false;
        }
    }

    private static bool HasSkipCleanOrInject(ISymbol member, SymbolSet symbols)
    {
        if (SymbolMatching.HasAttribute(member, symbols.SkipCleanAttribute) || SymbolMatching.HasAttribute(member, symbols.InjectAttribute))
        {
            return true;
        }

        foreach (AttributeData attr in member.GetAttributes())
        {
            string? attrName = attr.AttributeClass?.Name;
            if (attrName is "SkipClean" or "SkipCleanAttribute" or "Inject" or "InjectAttribute")
            {
                return true;
            }
        }

        return false;
    }
}
