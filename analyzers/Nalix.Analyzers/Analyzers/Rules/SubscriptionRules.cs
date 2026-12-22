// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX116: the handle of an SDK subscription is discarded.</summary>
internal static class SubscriptionRules
{
    internal static void AnalyzeDiscardedSubscription(OperationAnalysisContext context, IInvocationOperation invocation, PolicySymbols policy)
    {
        IMethodSymbol target = invocation.TargetMethod;
        if (target.ReturnType.SpecialType != SpecialType.System_IDisposable)
        {
            return;
        }

        INamedTypeSymbol? container = target.ContainingType;
        if (!SymbolEqualityComparer.Default.Equals(container, policy.TransportSessionSubscriptions)
            && !SymbolEqualityComparer.Default.Equals(container, policy.SubscriptionExtensions))
        {
            return;
        }

        // Only a result that is dropped on the floor is reported. Assigning, returning, passing it on or
        // wrapping it in `using` all keep a handle that can end the subscription.
        IOperation? parent = invocation.Parent;
        bool discarded = parent is IExpressionStatementOperation
            || (parent is ISimpleAssignmentOperation { Target: IDiscardOperation } assignment
                && assignment.Parent is IExpressionStatementOperation);

        if (discarded)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.DiscardedSubscription, invocation.Syntax, target.Name);
        }
    }
}
