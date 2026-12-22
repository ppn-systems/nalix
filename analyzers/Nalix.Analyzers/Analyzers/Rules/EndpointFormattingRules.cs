// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX072: allocating endpoint formatting in Nalix core code.</summary>
internal static class EndpointFormattingRules
{
    internal static void AnalyzeEndpointFormatting(OperationAnalysisContext context)
    {
        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!CoreAssemblies.IsNalixCoreAssembly(assemblyName))
        {
            return;
        }

        switch (context.Operation)
        {
            case IInvocationOperation invocation:
                AnalyzeEndpointInvocation(context, invocation);
                break;

            case IPropertyReferenceOperation propertyRef:
                AnalyzeEndpointPropertyReference(context, propertyRef);
                break;

            default:
                break;
        }
    }

    private static void AnalyzeEndpointInvocation(OperationAnalysisContext context, IInvocationOperation invocation)
    {
        IMethodSymbol targetMethod = invocation.TargetMethod;

        // Report IPAddress.ToString()
        if (targetMethod.Name == "ToString"
            && targetMethod.Parameters.Length == 0
            && invocation.Instance is not null
            && IsIPAddressType(invocation.Instance.Type))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.AllocatingEndpointFormatting,
                invocation.Syntax.GetLocation(),
                "IPAddress.ToString()"));
        }
    }

    private static void AnalyzeEndpointPropertyReference(OperationAnalysisContext context, IPropertyReferenceOperation propertyRef)
    {
        // Skip if inside TryFormatAddress (the zero-allocation alternative)
        if (IsInsideTryFormatAddress(context.Operation))
        {
            return;
        }

        string? propertyName = propertyRef.Property.Name;
        ITypeSymbol? containingType = propertyRef.Property.ContainingType;

        if (containingType is null)
        {
            return;
        }

        // Report INetworkEndpoint.Address (allocates in SocketEndpoint implementation)
        if (propertyName == "Address" && IsNetworkEndpointType(containingType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.AllocatingEndpointFormatting,
                propertyRef.Syntax.GetLocation(),
                $"{containingType.Name}.Address"));
        }
    }

    private static bool IsIPAddressType(ITypeSymbol? type)
    {
        return type is not null
            && type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Net.IPAddress";
    }

    private static bool IsNetworkEndpointType(ITypeSymbol type)
    {
        string fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return fullName is
            "global::Nalix.Abstractions.Networking.INetworkEndpoint"
            or "global::Nalix.Network.Internal.Transport.SocketEndpoint";
    }

    private static bool IsInsideTryFormatAddress(IOperation operation)
    {
        IOperation? current = operation.Parent;
        while (current is not null)
        {
            if (current is IInvocationOperation invocation
                && invocation.TargetMethod.Name == "TryFormatAddress")
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }
}
