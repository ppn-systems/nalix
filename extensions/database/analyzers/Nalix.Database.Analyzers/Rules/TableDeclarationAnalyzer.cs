// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Database.Analyzers.Diagnostics;
using Nalix.Database.Analyzers.Internal;

namespace Nalix.Database.Analyzers.Rules;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TableDeclarationAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(DatabaseDiagnosticDescriptors.TableMustBePartialStruct);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            INamedTypeSymbol? tableAttribute = startContext.Compilation.GetTypeByMetadataName(
                DatabaseKnownNames.TableAttributeMetadataName);
            if (tableAttribute is null)
            {
                return;
            }

            startContext.RegisterSymbolAction(
                symbolContext => ANALYZE_NAMED_TYPE(symbolContext, tableAttribute),
                SymbolKind.NamedType);
        });
    }

    private static void ANALYZE_NAMED_TYPE(SymbolAnalysisContext context, INamedTypeSymbol tableAttribute)
    {
        if (context.Symbol is not INamedTypeSymbol namedType)
        {
            return;
        }

        if (!HAS_ATTRIBUTE(namedType, tableAttribute))
        {
            return;
        }

        if (namedType.TypeKind == TypeKind.Struct && HAS_PARTIAL_DECLARATION(namedType, context.CancellationToken))
        {
            return;
        }

        Location location = namedType.Locations.Length > 0 ? namedType.Locations[0] : Location.None;
        context.ReportDiagnostic(Diagnostic.Create(
            DatabaseDiagnosticDescriptors.TableMustBePartialStruct,
            location,
            namedType.Name));
    }

    private static bool HAS_ATTRIBUTE(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        ImmutableArray<AttributeData> attributes = symbol.GetAttributes();
        for (int i = 0; i < attributes.Length; i++)
        {
            if (SymbolEqualityComparer.Default.Equals(attributes[i].AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HAS_PARTIAL_DECLARATION(INamedTypeSymbol namedType, System.Threading.CancellationToken cancellationToken)
    {
        ImmutableArray<SyntaxReference> references = namedType.DeclaringSyntaxReferences;
        for (int i = 0; i < references.Length; i++)
        {
            if (references[i].GetSyntax(cancellationToken) is StructDeclarationSyntax structSyntax &&
                structSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }
}
