// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX075: a <c>PacketScope&lt;T&gt;</c> local that is not disposed.</summary>
internal static class PacketScopeRules
{
    internal static void AnalyzeLocalDeclaration(SyntaxNodeAnalysisContext context, SymbolSet symbols)
    {
        if (context.Node is not LocalDeclarationStatementSyntax localDecl)
        {
            return;
        }

        if (localDecl.UsingKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.UsingKeyword))
        {
            return;
        }

        VariableDeclarationSyntax declaration = localDecl.Declaration;
        ITypeSymbol? declaredType = context.SemanticModel.GetTypeInfo(declaration.Type, context.CancellationToken).Type;

        if (declaredType is null)
        {
            return;
        }

        bool isPacketScope = false;
        if (declaredType is INamedTypeSymbol namedType
            && namedType.IsGenericType
            && SymbolMatching.IsSymbol(namedType.OriginalDefinition, symbols.PacketScopeType))
        {
            isPacketScope = true;
        }

        if (!isPacketScope)
        {
            return;
        }

        foreach (VariableDeclaratorSyntax variable in declaration.Variables)
        {
            if (IsPassedToDisposeOnCompletionAsync(context, variable))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.PacketScopeNotDisposed,
                variable.GetLocation(),
                variable.Identifier.Text,
                declaredType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
        }
    }

    private static bool IsPassedToDisposeOnCompletionAsync(SyntaxNodeAnalysisContext context, VariableDeclaratorSyntax variable)
    {
        ISymbol? localSymbol = context.SemanticModel.GetDeclaredSymbol(variable, context.CancellationToken);
        if (localSymbol is null)
        {
            return false;
        }

        BlockSyntax? enclosingBlock = variable.FirstAncestorOrSelf<BlockSyntax>();
        if (enclosingBlock is null)
        {
            return false;
        }

        foreach (InvocationExpressionSyntax invocation in enclosingBlock.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is MemberAccessExpressionSyntax memberAccess
                && memberAccess.Name.Identifier.Text == "DisposeOnCompletionAsync")
            {
                foreach (ArgumentSyntax arg in invocation.ArgumentList.Arguments)
                {
                    if (arg.Expression is IdentifierNameSyntax identifier)
                    {
                        SymbolInfo symbolInfo = context.SemanticModel.GetSymbolInfo(identifier, context.CancellationToken);
                        if (SymbolEqualityComparer.Default.Equals(symbolInfo.Symbol, localSymbol))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }
}
