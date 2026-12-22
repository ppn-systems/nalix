// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for the <c>NetworkApplicationBuilder</c> call chain.</summary>
internal static class NetworkApplicationRules
{
    internal static void AnalyzeNetworkApplicationBuildInvocation(OperationAnalysisContext context, IInvocationOperation invocation)
    {
        if (invocation.Instance is null)
        {
            return;
        }

        bool hasConnectionHub = ContainsInvocation(invocation.Instance, "UseConnectionHub");
        bool hasBufferPoolManager = ContainsInvocation(invocation.Instance, "UseBufferPoolManager");
        // MapTcp is the TCP binding; ListenTcp is its obsolete alias.
        bool hasTcpBinding = ContainsInvocation(invocation.Instance, "MapTcp") || ContainsInvocation(invocation.Instance, "ListenTcp");
        bool hasDatagramBinding = ContainsInvocation(invocation.Instance, "MapDatagram");

        if (!hasBufferPoolManager)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.NetworkHostingMissingBufferPoolManager, invocation.Syntax.GetLocation());
        }

        if (!hasConnectionHub)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.NetworkHostingMissingConnectionHub, invocation.Syntax.GetLocation());
        }

        if (!hasTcpBinding)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.NetworkHostingMissingTcpBinding, invocation.Syntax.GetLocation());
        }

        if (hasDatagramBinding && !hasTcpBinding)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.NetworkHostingUdpWithoutTcpBinding, invocation.Syntax.GetLocation());
        }
    }

    internal static void AnalyzeNetworkApplicationTypeRegistration(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        ITypeSymbol typeArgument,
        DiagnosticDescriptor descriptor)
    {
        if (typeArgument.TypeKind != TypeKind.Class
            || typeArgument.IsAbstract
            || typeArgument is ITypeParameterSymbol)
        {
            DiagnosticReporter.Report(
                context,
                descriptor,
                invocation.Syntax.GetLocation(),
                typeArgument.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        }
    }

    private static bool ContainsInvocation(IOperation? operation, string methodName)
    {
        IOperation? current = operation;
        while (current is not null)
        {
            if (current is IInvocationOperation invocation)
            {
                if (invocation.TargetMethod.Name == methodName)
                {
                    return true;
                }

                current = invocation.Instance;
                continue;
            }

            if (current is IConversionOperation conversion)
            {
                current = conversion.Operand;
                continue;
            }

            if (current is ILocalReferenceOperation localRef)
            {
                return CheckSymbolUsage(localRef, localRef.Local, methodName);
            }

            if (current is IParameterReferenceOperation paramRef)
            {
                return CheckSymbolUsage(paramRef, paramRef.Parameter, methodName);
            }

            break;
        }

        return false;
    }

    private static bool CheckSymbolUsage(IOperation reference, ISymbol symbol, string methodName)
    {
        IOperation? root = reference.Parent;
        while (root is not null && root.Kind != OperationKind.MethodBody && root.Kind != OperationKind.AnonymousFunction)
        {
            root = root.Parent;
        }

        if (root is null)
        {
            return false;
        }

        foreach (IOperation desc in root.Descendants())
        {
            if (desc is IInvocationOperation invocation && invocation.TargetMethod.Name == methodName)
            {
                if (IsMatchingSymbol(invocation.Instance, symbol))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsMatchingSymbol(IOperation? operation, ISymbol symbol)
    {
        while (operation is IInvocationOperation invocation)
        {
            operation = invocation.Instance;
        }

        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        if (operation is ILocalReferenceOperation localRef)
        {
            return SymbolEqualityComparer.Default.Equals(localRef.Local, symbol);
        }

        if (operation is IParameterReferenceOperation paramRef)
        {
            return SymbolEqualityComparer.Default.Equals(paramRef.Parameter, symbol);
        }

        return false;
    }
}
