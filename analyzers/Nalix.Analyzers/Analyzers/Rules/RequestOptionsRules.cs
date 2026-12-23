// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>
/// Rules for <c>RequestOptions</c> and the <c>RequestAsync</c> / <c>TryRequestAsync</c> calls that use them, including NALIX115 (retrying a packet that is
/// not <c>[PacketIdempotent]</c>).
/// </summary>
internal static class RequestOptionsRules
{
    internal static void AnalyzeRequestOptionsInvocation(OperationAnalysisContext context, IInvocationOperation invocation, SymbolSet symbols)
    {
        IMethodSymbol targetMethod = invocation.TargetMethod;

        if (SymbolMatching.IsSymbol(targetMethod.ContainingType, symbols.RequestOptionsType))
        {
            if (targetMethod.Name == "WithRetry"
                && invocation.Arguments.Length == 1
                && OperationValues.TryGetConstantInt(invocation.Arguments[0].Value, out int retryCount)
                && retryCount < 0)
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.RequestOptionsRetryCountNegative, invocation.Syntax.GetLocation(), retryCount);
            }

            if (targetMethod.Name == "WithTimeout"
                && invocation.Arguments.Length == 1
                && OperationValues.TryGetConstantInt(invocation.Arguments[0].Value, out int timeoutMs)
                && timeoutMs < 0)
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.RequestOptionsTimeoutNegative, invocation.Syntax.GetLocation(), timeoutMs);
            }

            return;
        }

        if (!SymbolMatching.IsSymbol(targetMethod.ContainingType, symbols.RequestExtensionsType)
            || targetMethod.Name is not ("RequestAsync" or "TryRequestAsync"))
        {
            return;
        }

        // By parameter, not position: named arguments keep their written order in Arguments.
        IArgumentOperation? optionsArgument = invocation.Arguments.FirstOrDefault(static argument => argument.Parameter?.Name == "options");
        if (optionsArgument is null || optionsArgument.IsImplicit || OperationValues.IsNullLiteral(optionsArgument.Value))
        {
            return;
        }

        if (TryGetTimeoutAndRetryValues(optionsArgument.Value, symbols, out int? timeoutMsValue, out int? retryCountValue, out bool retriesOnRejection)
            && !retriesOnRejection
            && timeoutMsValue == 0
            && retryCountValue.HasValue
            && retryCountValue.Value > 0)
        {
            DiagnosticReporter.Report(
                context,
                DiagnosticDescriptors.RequestOptionsInfiniteTimeoutWithRetry,
                invocation.Syntax.GetLocation(),
                retryCountValue.Value);
        }

    }

    internal static void AnalyzeRetryOnNonIdempotentPacket(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        SymbolSet symbols,
        PolicySymbols policy)
    {
        IMethodSymbol target = invocation.TargetMethod;
        if (policy.PacketIdempotentAttribute is null
            || symbols.RequestExtensionsType is null
            || !SymbolEqualityComparer.Default.Equals(target.ContainingType, symbols.RequestExtensionsType))
        {
            return;
        }

        IOperation? request = null;
        IOperation? options = null;
        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            // Omitted optional arguments are implicit and carry the parameter default, not a caller choice.
            if (argument.IsImplicit)
            {
                continue;
            }

            switch (argument.Parameter?.Name)
            {
                case "request":
                    request = argument.Value;
                    break;
                case "options":
                    options = argument.Value;
                    break;
                default:
                    break;
            }
        }

        if (request is null
            || options is null
            || OperationValues.IsNullLiteral(options)
            || !TryGetTimeoutAndRetryValues(options, symbols, out _, out int? retryCount, out _)
            || retryCount is not > 0)
        {
            return;
        }

        // [PacketIdempotent] is not inherited, so only the exact static type of the request counts. An interface
        // or abstract type says nothing about the packet that is actually sent, so stay silent.
        if (OperationValues.UnwrapConversions(request).Type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } packetType
            || SymbolMatching.HasAttributeExact(packetType, policy.PacketIdempotentAttribute))
        {
            return;
        }

        DiagnosticReporter.Report(context, DiagnosticDescriptors.RetryOnNonIdempotentPacket, invocation.Syntax, target.Name, packetType.Name, retryCount.Value);
    }

    // retriesOnRejection: RetryOnRejection is true or unknown, so retries work even with an infinite timeout.
    private static bool TryGetTimeoutAndRetryValues(
        IOperation operation,
        SymbolSet symbols,
        out int? timeoutMs,
        out int? retryCount,
        out bool retriesOnRejection)
    {
        timeoutMs = null;
        retryCount = null;
        retriesOnRejection = false;

        if (operation is IPropertyReferenceOperation propertyReference
            && propertyReference.Property.Name == "Default"
            && SymbolMatching.IsSymbol(propertyReference.Member.ContainingType, symbols.RequestOptionsType))
        {
            timeoutMs = 5000;
            retryCount = 0;
            return true;
        }

        if (operation is IObjectCreationOperation creation
            && SymbolMatching.IsSymbol(creation.Type, symbols.RequestOptionsType))
        {
            timeoutMs = 5000;
            retryCount = 0;

            IEnumerable<ISimpleAssignmentOperation> assignments = creation.Initializer?.Initializers
                .OfType<ISimpleAssignmentOperation>() ?? [];

            foreach (ISimpleAssignmentOperation assignment in assignments)
            {
                if (assignment.Target is not IPropertyReferenceOperation targetProperty)
                {
                    continue;
                }

                if (targetProperty.Property.Name == "TimeoutMs"
                    && OperationValues.TryGetConstantInt(assignment.Value, out int timeout))
                {
                    timeoutMs = timeout;
                }
                else if (targetProperty.Property.Name == "RetryCount"
                    && OperationValues.TryGetConstantInt(assignment.Value, out int retry))
                {
                    retryCount = retry;
                }
                else if (targetProperty.Property.Name == "RetryOnRejection")
                {
                    retriesOnRejection = !IsConstantFalse(assignment.Value);
                }
            }

            return true;
        }

        if (operation is IInvocationOperation invocation
            && SymbolMatching.IsSymbol(invocation.TargetMethod.ContainingType, symbols.RequestOptionsType))
        {
            bool hasInstanceValues = invocation.Instance is not null
                && TryGetTimeoutAndRetryValues(invocation.Instance, symbols, out timeoutMs, out retryCount, out retriesOnRejection);

            if (!hasInstanceValues)
            {
                timeoutMs = 5000;
                retryCount = 0;

                // An instance that cannot be read may already have RetryOnRejection set.
                retriesOnRejection = invocation.Instance is not null;
            }

            if (invocation.TargetMethod.Name == "WithTimeout"
                && invocation.Arguments.Length == 1
                && OperationValues.TryGetConstantInt(invocation.Arguments[0].Value, out int timeout))
            {
                timeoutMs = timeout;
            }
            else if (invocation.TargetMethod.Name == "WithRetry"
                     && invocation.Arguments.Length == 1
                     && OperationValues.TryGetConstantInt(invocation.Arguments[0].Value, out int retry))
            {
                retryCount = retry;
            }
            else if (invocation.TargetMethod.Name == "WithRetryOnRejection"
                     && invocation.Arguments.Length == 1)
            {
                // An omitted argument is still listed, carrying the default (true).
                retriesOnRejection = !IsConstantFalse(invocation.Arguments[0].Value);
            }

            return true;
        }

        return false;
    }

    private static bool IsConstantFalse(IOperation operation)
        => operation.ConstantValue is { HasValue: true, Value: false };
}
