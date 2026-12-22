// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for <c>[Inject]</c> fields.</summary>
internal static class InjectionRules
{
    internal static void AnalyzeFieldDeclaration(SyntaxNodeAnalysisContext context, SymbolSet symbols)
    {
        FieldDeclarationSyntax fieldDeclaration = (FieldDeclarationSyntax)context.Node;
        if (symbols.InjectAttribute is null || fieldDeclaration.AttributeLists.Count == 0)
        {
            return;
        }

        bool isReadOnly = false;
        foreach (SyntaxToken modifier in fieldDeclaration.Modifiers)
        {
            if (modifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ReadOnlyKeyword))
            {
                isReadOnly = true;
                break;
            }
        }

        if (!isReadOnly)
        {
            return;
        }

        // Bound, not matched by name: [Inject] may be written through an alias, and another library's
        // InjectAttribute is not the one the generator assigns.
        foreach (VariableDeclaratorSyntax variable in fieldDeclaration.Declaration.Variables)
        {
            if (context.SemanticModel.GetDeclaredSymbol(variable, context.CancellationToken) is IFieldSymbol field
                && SymbolMatching.HasAttribute(field, symbols.InjectAttribute))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.InjectFieldCannotBeReadOnly,
                    variable.GetLocation(),
                    variable.Identifier.Text));
            }
        }
    }
}
