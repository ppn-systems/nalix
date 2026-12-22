// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>Creates and reports diagnostics at a symbol, a syntax node or a location.</summary>
internal static class DiagnosticReporter
{

    internal static void Report(SymbolAnalysisContext context, DiagnosticDescriptor descriptor, IMethodSymbol methodSymbol, params object[] messageArgs)
    {
        Location? location = methodSymbol.Locations.FirstOrDefault(static l => l.IsInSource);
        if (location is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));
        }
    }

    internal static void Report(SymbolAnalysisContext context, DiagnosticDescriptor descriptor, ISymbol symbol, params object[] messageArgs)
    {
        Location? location = symbol.Locations.FirstOrDefault(static l => l.IsInSource);
        if (location is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));
        }
    }

    internal static void Report(OperationAnalysisContext context, DiagnosticDescriptor descriptor, Location location, params object[] messageArgs)
        => context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));

    internal static void Report(OperationAnalysisContext context, DiagnosticDescriptor descriptor, SyntaxNode syntax, params object[] messageArgs)
    {
        Location location = syntax.GetLocation();
        context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));
    }
}
