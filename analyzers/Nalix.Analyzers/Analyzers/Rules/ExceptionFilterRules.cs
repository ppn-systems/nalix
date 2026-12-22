// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX073: unguarded <c>catch (Exception)</c> in Nalix core code.</summary>
internal static class ExceptionFilterRules
{
    internal static void AnalyzeCatchClause(OperationAnalysisContext context, SymbolSet symbols)
    {
        ICatchClauseOperation catchClause = (ICatchClauseOperation)context.Operation;

        if (catchClause.ExceptionType is null
            || !SymbolMatching.IsSymbol(catchClause.ExceptionType, symbols.CaughtExceptionType))
        {
            return;
        }

        if (!CoreAssemblies.IsNalixCoreAssembly(context.Operation.SemanticModel?.Compilation?.Assembly.Name))
        {
            return;
        }

        if (catchClause.Filter is not null && ContainsExceptionClassifierInvocation(catchClause.Filter, symbols))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.UnguardedCatchException,
            catchClause.Syntax.GetLocation()));
    }

    private static bool ContainsExceptionClassifierInvocation(IOperation filter, SymbolSet symbols)
    {
        // The filter itself may be the invocation (e.g. when (ExceptionClassifier.IsNonFatal(ex)))
        if (filter is IInvocationOperation directInvocation
            && SymbolMatching.IsSymbol(directInvocation.TargetMethod.ContainingType, symbols.ExceptionClassifierType)
            && directInvocation.TargetMethod.Name == "IsNonFatal")
        {
            return true;
        }

        foreach (IOperation child in filter.ChildOperations)
        {
            if (ContainsExceptionClassifierInvocationRecursive(child, symbols))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsExceptionClassifierInvocationRecursive(IOperation operation, SymbolSet symbols)
    {
        if (operation is IInvocationOperation invocation
            && SymbolMatching.IsSymbol(invocation.TargetMethod.ContainingType, symbols.ExceptionClassifierType)
            && invocation.TargetMethod.Name == "IsNonFatal")
        {
            return true;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            if (ContainsExceptionClassifierInvocationRecursive(child, symbols))
            {
                return true;
            }
        }

        return false;
    }
}
