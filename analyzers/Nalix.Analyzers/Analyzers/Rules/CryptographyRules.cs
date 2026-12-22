// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX071: disallowed <c>System.Security.Cryptography</c> usage in Nalix core code.</summary>
internal static class CryptographyRules
{
    internal static void AnalyzeCryptographyUsage(OperationAnalysisContext context)
    {
        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!CoreAssemblies.IsNalixCoreAssembly(assemblyName))
        {
            return;
        }

        ITypeSymbol? targetType = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod.ContainingType,
            IObjectCreationOperation creation => creation.Type,
            _ => null
        };

        if (targetType is null || !IsInCryptoNamespace(targetType))
        {
            return;
        }

        string usedMember = context.Operation switch
        {
            IInvocationOperation inv => $"{inv.TargetMethod.ContainingType.Name}.{inv.TargetMethod.Name}",
            IObjectCreationOperation cr => cr.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "unknown",
            _ => "unknown"
        };

        if (IsAllowedCryptographyUsage(context.Operation, targetType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.DisallowedCryptographyUsage,
            context.Operation.Syntax.GetLocation(),
            usedMember));
    }

    private static bool IsInCryptoNamespace(ITypeSymbol typeSymbol)
    {
        INamespaceSymbol? ns = typeSymbol.ContainingNamespace;
        while (ns is not null)
        {
            if (ns.Name == "Cryptography"
                && ns.ContainingNamespace?.Name == "Security"
                && ns.ContainingNamespace?.ContainingNamespace?.Name == "System"
                && ns.ContainingNamespace?.ContainingNamespace?.ContainingNamespace?.IsGlobalNamespace == true)
            {
                return true;
            }

            ns = ns.ContainingNamespace;
        }

        return false;
    }

    private static bool IsAllowedCryptographyUsage(IOperation operation, ITypeSymbol targetType)
    {
        // Allowlist 1: CryptographicOperations.FixedTimeEquals
        // Nalix has BitwiseOperations.FixedTimeEquals but this BCL call is a
        // known-compat shim until all call sites are migrated.
        if (operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name == "FixedTimeEquals"
            && targetType.Name == "CryptographicOperations")
        {
            return true;
        }

        // Allowlist 2: Platform fallback shims in OsCsprng-like files.
        // Check if the containing method or type is in a known CSPRNG shim.
        ISymbol? containingSymbol = operation.SemanticModel?.GetEnclosingSymbol(
            operation.Syntax.Span.Start, System.Threading.CancellationToken.None);

        if (containingSymbol is not null)
        {
            INamedTypeSymbol? containingType = containingSymbol switch
            {
                IMethodSymbol method => method.ContainingType,
                IFieldSymbol field => field.ContainingType,
                IPropertySymbol prop => prop.ContainingType,
                _ => null
            };

            if (containingType is not null && IsApprovedCryptoShimType(containingType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsApprovedCryptoShimType(INamedTypeSymbol typeSymbol)
    {
        // Allow types named OsCsprng, OsRandom, or similar platform CSPRNG shims.
        string name = typeSymbol.Name;
        return name is "OsCsprng" or "OsRandom" or "PlatformCsprng";
    }
}
