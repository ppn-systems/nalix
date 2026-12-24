// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for the <c>NetworkApplicationBuilder</c> call chain.</summary>
internal static class NetworkApplicationRules
{
    internal static void AnalyzeNetworkApplicationBuildInvocation(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        SymbolSet symbols)
    {
        // Parts of the configuration that are not visible here could contain any call, so nothing is reported then.
        if (invocation.Instance is null || !TryGetConfiguredCalls(invocation.Instance, symbols, out BuilderCalls calls))
        {
            return;
        }

        bool hasListener = (calls & BuilderCalls.Listener) != 0;

        if ((calls & BuilderCalls.BufferPoolManager) == 0)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.NetworkHostingMissingBufferPoolManager, invocation.Syntax.GetLocation());
        }

        if ((calls & BuilderCalls.ConnectionHub) == 0)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.NetworkHostingMissingConnectionHub, invocation.Syntax.GetLocation());
        }

        if (!hasListener)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.NetworkHostingMissingTcpBinding, invocation.Syntax.GetLocation());
        }

        if ((calls & BuilderCalls.Datagram) != 0 && !hasListener)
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

    /// <summary>
    /// Collects the calls made on the builder behind <paramref name="receiver"/>. Returns <see langword="false"/> when
    /// some of them can be out of sight: the chain must start where the builder is created, directly or through a local
    /// that never leaves the enclosing member.
    /// </summary>
    private static bool TryGetConfiguredCalls(IOperation receiver, SymbolSet symbols, out BuilderCalls calls)
    {
        calls = BuilderCalls.None;
        IOperation root = WalkToChainRoot(receiver, symbols, ref calls);

        return root is ILocalReferenceOperation reference
            ? TryCollectLocalCalls(reference, symbols, ref calls)
            : IsBuilderCreation(root, symbols);
    }

    private static IOperation WalkToChainRoot(IOperation operation, SymbolSet symbols, ref BuilderCalls calls)
    {
        while (true)
        {
            if (operation is IConversionOperation { OperatorMethod: null } conversion)
            {
                operation = conversion.Operand;
            }
            else if (operation is IInvocationOperation { Instance: { } instance } invocation
                && IsHostingBuilder(invocation.TargetMethod.ContainingType, symbols))
            {
                calls |= Classify(invocation.TargetMethod.Name);
                operation = instance;
            }
            else
            {
                return operation;
            }
        }
    }

    private static bool IsBuilderCreation(IOperation operation, SymbolSet symbols)
        => operation switch
        {
            IObjectCreationOperation creation => SymbolMatching.IsSymbol(creation.Type, symbols.NetworkApplicationBuilderType),
            IInvocationOperation { Instance: null, TargetMethod.Name: "CreateBuilder" } factory
                => SymbolMatching.IsSymbol(factory.TargetMethod.ContainingType, symbols.NetworkApplicationType),
            _ => false
        };

    private static bool TryCollectLocalCalls(ILocalReferenceOperation reference, SymbolSet symbols, ref BuilderCalls calls)
    {
        ILocalSymbol local = reference.Local;
        IOperation member = reference;
        while (member.Parent is not null)
        {
            member = member.Parent;
        }

        // A reference from a lambda or local function that does not also declare the local is a capture.
        IOperation? declaringFunction = null;
        IOperation? initializer = null;

        foreach (IOperation operation in member.Descendants())
        {
            if (operation is IVariableDeclaratorOperation declarator
                && SymbolEqualityComparer.Default.Equals(declarator.Symbol, local))
            {
                initializer = declarator.Initializer?.Value;
                declaringFunction = GetEnclosingFunction(declarator);
            }
            else if (operation is ILocalReferenceOperation use
                && SymbolEqualityComparer.Default.Equals(use.Local, local))
            {
                // The declaration precedes every use, so declaringFunction is already known.
                if (initializer is null
                    || GetEnclosingFunction(use) != declaringFunction
                    || !TryCollectReceiverCalls(use, symbols, ref calls))
                {
                    return false;
                }
            }
        }

        return initializer is not null && IsBuilderCreation(WalkToChainRoot(initializer, symbols, ref calls), symbols);
    }

    /// <summary>
    /// Collects the chain that starts at <paramref name="reference"/>. Returns <see langword="false"/> when the reference
    /// is not the receiver of a call, or when the chain ends in a builder that is then used: passed, returned or stored.
    /// </summary>
    private static bool TryCollectReceiverCalls(IOperation reference, SymbolSet symbols, ref BuilderCalls calls)
    {
        IOperation current = reference;
        bool isReceiver = false;

        while (true)
        {
            if (current.Parent is IConversionOperation { OperatorMethod: null } conversion)
            {
                current = conversion;
            }
            else if (current.Parent is IInvocationOperation invocation
                && invocation.Instance == current
                && IsHostingBuilder(invocation.TargetMethod.ContainingType, symbols))
            {
                calls |= Classify(invocation.TargetMethod.Name);
                current = invocation;
                isReceiver = true;
            }
            else
            {
                break;
            }
        }

        return isReceiver && (!IsHostingBuilder(current.Type, symbols) || IsDiscarded(current));
    }

    private static bool IsDiscarded(IOperation value)
        => value.Parent is IExpressionStatementOperation
           || value.Parent is ISimpleAssignmentOperation { Target: IDiscardOperation, Parent: IExpressionStatementOperation };

    private static IOperation? GetEnclosingFunction(IOperation operation)
    {
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current.Kind is OperationKind.AnonymousFunction or OperationKind.LocalFunction)
            {
                return current;
            }
        }

        return null;
    }

    private static bool IsHostingBuilder(ITypeSymbol? type, SymbolSet symbols)
        => type is INamedTypeSymbol named
           && (SymbolMatching.IsNetworkApplicationBuilder(named, symbols.NetworkApplicationBuilderType)
               || SymbolMatching.IsSymbol(named, symbols.ProtocolBindingBuilderType)
               || SymbolMatching.IsSymbol(named, symbols.WebSocketBindingBuilderType));

    private static BuilderCalls Classify(string methodName)
        => methodName switch
        {
            "UseBufferPoolManager" => BuilderCalls.BufferPoolManager,
            "UseConnectionHub" => BuilderCalls.ConnectionHub,
            // ListenTcp and ListenWebSocket are the obsolete aliases of MapTcp and MapWebSocket.
            "MapTcp" or "ListenTcp" or "MapWebSocket" or "ListenWebSocket" or "AddListener" => BuilderCalls.Listener,
            "MapDatagram" => BuilderCalls.Datagram,
            _ => BuilderCalls.None
        };

    [Flags]
    private enum BuilderCalls
    {
        None = 0,
        BufferPoolManager = 1,
        ConnectionHub = 2,
        Listener = 4,
        Datagram = 8
    }
}
