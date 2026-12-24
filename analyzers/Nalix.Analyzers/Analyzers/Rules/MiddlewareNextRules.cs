// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>
/// NALIX123: <c>IPacketMiddleware&lt;T&gt;.InvokeAsync</c> calls its <c>next</c> delegate again.
/// </summary>
/// <remarks>
/// A call of <c>next</c> is reported when every path to it has already called <c>next</c>, or when it can run again after
/// itself. A <c>catch</c> or <c>finally</c> whose <c>try</c> block starts by calling <c>next</c> follows that call.
/// Calls that only some paths repeat are not reported: conditions in middleware are often correlated.
/// </remarks>
internal static class MiddlewareNextRules
{
    internal static void AnalyzeNextCalls(OperationBlockAnalysisContext context, SymbolSet symbols)
    {
        if (context.OwningSymbol is not IMethodSymbol { Parameters.Length: 2 } method
            || !PacketContextEscapeRules.IsMiddlewareInvoke(method, symbols))
        {
            return;
        }

        IParameterSymbol next = method.Parameters[1];
        foreach (IOperation root in context.OperationBlocks)
        {
            if (root is IBlockOperation body)
            {
                Analyze(context, body, next);
            }
        }
    }

    private static void Analyze(OperationBlockAnalysisContext context, IBlockOperation body, IParameterSymbol next)
    {
        CancellationToken cancellationToken = context.CancellationToken;

        // Whether the body, nested functions included, reads 'next' and never writes it.
        bool usesNext = false;
        Stack<IOperation> pending = new();
        pending.Push(body);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IOperation operation = pending.Pop();
            if (operation is IParameterReferenceOperation reference && SymbolEqualityComparer.Default.Equals(reference.Parameter, next))
            {
                if (IsWritten(reference))
                {
                    return;
                }

                usesNext = true;
            }

            foreach (IOperation child in operation.ChildOperations)
            {
                pending.Push(child);
            }
        }

        if (!usesNext)
        {
            return;
        }

        if (NextCallFlow.TryCreate(context.GetControlFlowGraph(body), next, cancellationToken) is not { } flow)
        {
            return;
        }

        foreach (SyntaxNode call in flow.FindRepeatedCalls())
        {
            context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MiddlewareCallsNextAgain, call.GetLocation(), next.Name));
        }
    }

    private static bool IsWritten(IOperation reference)
    {
        IOperation current = reference;
        while (current.Parent is ITupleOperation tuple)
        {
            current = tuple;
        }

        return current.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target == current
                || (assignment is ISimpleAssignmentOperation { IsRef: true } && assignment.Value == current),
            IArgumentOperation argument => argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out,
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator } => declarator.Symbol.RefKind == RefKind.Ref,
            _ => false
        };
    }
}
