// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>
/// NALIX116: the handle of an SDK subscription is discarded. NALIX122: the callback of an SDK subscription blocks on a
/// request, so the response cannot be read while it blocks.
/// </summary>
internal static class SubscriptionRules
{
    internal static void AnalyzeDiscardedSubscription(OperationAnalysisContext context, IInvocationOperation invocation, PolicySymbols policy)
    {
        IMethodSymbol target = invocation.TargetMethod;
        if (target.ReturnType.SpecialType != SpecialType.System_IDisposable)
        {
            return;
        }

        if (!IsSubscriptionMethod(target, policy))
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

    internal static void AnalyzeBlockingCallback(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        SymbolSet symbols,
        PolicySymbols policy,
        ConcurrentDictionary<(SyntaxTree, TextSpan), bool> reported)
    {
        if (!IsSubscriptionMethod(invocation.TargetMethod, policy))
        {
            return;
        }

        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            // By name, so that neither the predicate nor the disconnect callback is read.
            if (argument.Parameter?.Name is not ("handler" or "onMessage" or "onMessageReceived")
                || OperationValues.UnwrapConversions(argument.Value) is not IDelegateCreationOperation creation)
            {
                continue;
            }

            IOperation? body = creation.Target switch
            {
                IAnonymousFunctionOperation function => function.Body,
                IMethodReferenceOperation reference => FindBody(context, reference.Method),
                _ => null
            };

            if (body is not null)
            {
                ReportBlockingWaits(context, body, symbols, policy, reported);
            }
        }
    }

    private static bool IsSubscriptionMethod(IMethodSymbol method, PolicySymbols policy)
    {
        INamedTypeSymbol? container = method.ContainingType;
        return container is not null
               && (SymbolEqualityComparer.Default.Equals(container, policy.TransportSessionSubscriptions)
                   || SymbolEqualityComparer.Default.Equals(container, policy.SubscriptionExtensions));
    }

    /// <summary>
    /// Returns the body of a method or local function that is passed as a method group and declared in the same file
    /// as the subscription. Another file would need its own semantic model.
    /// </summary>
    private static IOperation? FindBody(OperationAnalysisContext context, IMethodSymbol method)
    {
        // An override can replace the body of a virtual method, so its code does not certainly run.
        if ((method.IsVirtual || method.IsAbstract || (method.IsOverride && !method.IsSealed)) && !method.ContainingType.IsSealed)
        {
            return null;
        }

        if (context.Operation.SemanticModel is not { } model)
        {
            return null;
        }

        IMethodSymbol definition = method.OriginalDefinition;
        definition = definition.PartialImplementationPart ?? definition;

        foreach (SyntaxReference reference in definition.DeclaringSyntaxReferences)
        {
            if (reference.SyntaxTree != model.SyntaxTree)
            {
                continue;
            }

            switch (model.GetOperation(reference.GetSyntax(context.CancellationToken), context.CancellationToken))
            {
                case IMethodBodyOperation methodBody:
                    return methodBody;
                case ILocalFunctionOperation localFunction:
                    return localFunction.Body;
                default:
                    break;
            }
        }

        return null;
    }

    private static void ReportBlockingWaits(
        OperationAnalysisContext context,
        IOperation body,
        SymbolSet symbols,
        PolicySymbols policy,
        ConcurrentDictionary<(SyntaxTree, TextSpan), bool> reported)
    {
        List<(IOperation Wait, IOperation Task)> waits = [];
        Dictionary<ILocalSymbol, int> statusReads = new(SymbolEqualityComparer.Default);
        int firstAwaitEnd = int.MaxValue;

        // An explicit stack: a long chain of operators nests one level per term and would overflow the call stack.
        Stack<IOperation> pending = new();
        pending.Push(body);

        while (pending.Count > 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            IOperation operation = pending.Pop();

            // A nested lambda or local function may run elsewhere (Task.Run), and nameof runs nothing.
            if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation or INameOfOperation)
            {
                continue;
            }

            if (IsAwait(operation) && operation.Syntax.Span.End < firstAwaitEnd)
            {
                firstAwaitEnd = operation.Syntax.Span.End;
            }

            if (GetStatusReadLocal(operation, policy) is { } local
                && (!statusReads.TryGetValue(local, out int position) || operation.Syntax.SpanStart < position))
            {
                statusReads[local] = operation.Syntax.SpanStart;
            }

            if (GetBlockedTask(operation, policy) is { } task)
            {
                waits.Add((operation, task));
            }

            foreach (IOperation child in operation.ChildOperations)
            {
                pending.Push(child);
            }
        }

        waits.Sort(static (x, y) => x.Wait.Syntax.SpanStart.CompareTo(y.Wait.Syntax.SpanStart));
        HashSet<ILocalSymbol> blockedLocals = new(SymbolEqualityComparer.Default);

        foreach ((IOperation wait, IOperation task) in waits)
        {
            int start = wait.Syntax.SpanStart;

            // After an await the handler has normally left the receive loop, and the task may be complete.
            if (firstAwaitEnd <= start || GetPeerWait(task, symbols, policy, context.CancellationToken) is not { } blocked)
            {
                continue;
            }

            if (UnwrapTask(task, policy) is ILocalReferenceOperation reference
                && ((statusReads.TryGetValue(reference.Local, out int read) && read < start) || !blockedLocals.Add(reference.Local)))
            {
                continue;
            }

            // A handler that several subscriptions use is read once for each of them.
            if (reported.TryAdd((wait.Syntax.SyntaxTree, wait.Syntax.Span), true))
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.BlockingRequestInSubscription, wait.Syntax, blocked.Name);
            }
        }
    }

    private static bool IsAwait(IOperation operation)
        => operation is IAwaitOperation
            or IForEachLoopOperation { IsAsynchronous: true }
            or IUsingOperation { IsAsynchronous: true }
            or IUsingDeclarationOperation { IsAsynchronous: true };

    /// <summary>Returns the local task whose completion state <paramref name="operation"/> reads.</summary>
    private static ILocalSymbol? GetStatusReadLocal(IOperation operation, PolicySymbols policy)
        => operation is IPropertyReferenceOperation
        {
            Property.Name: "IsCompleted" or "IsCompletedSuccessfully" or "IsFaulted" or "IsCanceled" or "Status",
            Instance: { } instance
        } property
            && IsTaskType(property.Property.ContainingType, policy)
            && UnwrapTask(instance, policy) is ILocalReferenceOperation reference
                ? reference.Local
                : null;

    /// <summary>Returns what <c>.Result</c>, <c>.Wait(...)</c> or <c>.GetAwaiter().GetResult()</c> blocks on.</summary>
    private static IOperation? GetBlockedTask(IOperation operation, PolicySymbols policy)
    {
        return operation switch
        {
            IPropertyReferenceOperation { Property.Name: "Result", Instance: { } instance } property
                when IsTaskType(property.Property.ContainingType, policy) => instance,
            IInvocationOperation { TargetMethod.Name: "Wait", Instance: { } instance } wait
                when IsTaskType(wait.TargetMethod.ContainingType, policy) => instance,
            IInvocationOperation { TargetMethod.Name: "GetResult", Instance: { } awaiter }
                when OperationValues.UnwrapConversions(awaiter) is IInvocationOperation { TargetMethod.Name: "GetAwaiter" } getAwaiter
                => getAwaiter.Instance,
            _ => null
        };
    }

    /// <summary>Removes conversions, <c>AsTask()</c> and <c>ConfigureAwait(...)</c> from a task.</summary>
    private static IOperation UnwrapTask(IOperation operation, PolicySymbols policy)
    {
        while (true)
        {
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    break;
                case IInvocationOperation { TargetMethod.Name: "AsTask" or "ConfigureAwait", Instance: { } instance } adapter
                    when IsTaskType(adapter.TargetMethod.ContainingType, policy):
                    operation = instance;
                    break;
                default:
                    return operation;
            }
        }
    }

    private static bool IsTaskType(INamedTypeSymbol type, PolicySymbols policy)
    {
        INamedTypeSymbol definition = type.OriginalDefinition;
        return SymbolEqualityComparer.Default.Equals(definition, policy.TaskType)
               || SymbolEqualityComparer.Default.Equals(definition, policy.GenericTaskType)
               || SymbolEqualityComparer.Default.Equals(definition, policy.ValueTaskType)
               || SymbolEqualityComparer.Default.Equals(definition, policy.GenericValueTaskType);
    }

    /// <summary>
    /// Returns the method that waits for the peer when <paramref name="task"/> comes directly from a call to it, or
    /// from a local that is initialised with such a call and never written again.
    /// </summary>
    private static IMethodSymbol? GetPeerWait(IOperation task, SymbolSet symbols, PolicySymbols policy, CancellationToken cancellationToken)
    {
        IOperation source = UnwrapTask(task, policy);

        if (source is ILocalReferenceOperation local)
        {
            if (GetSingleValue(local, cancellationToken) is not { } value)
            {
                return null;
            }

            source = UnwrapTask(value, policy);
        }

        if (source is not IInvocationOperation call)
        {
            return null;
        }

        IMethodSymbol method = call.TargetMethod;
        INamedTypeSymbol container = method.ContainingType;

        if (container.TypeKind == TypeKind.Interface)
        {
            return SymbolMatching.HasAttributeExact(container.OriginalDefinition, symbols.RpcServiceAttribute)
                   && HasResponse(method.ReturnType, symbols, policy)
                ? method
                : null;
        }

        foreach ((INamedTypeSymbol type, string name) in policy.PeerWaits)
        {
            if (method.Name == name && SymbolEqualityComparer.Default.Equals(container, type))
            {
                return method;
            }
        }

        return null;
    }

    /// <summary>
    /// The generated RPC client only sends for <c>Task</c> and <c>ValueTask</c>; it waits for a response when there is
    /// a result type.
    /// </summary>
    private static bool HasResponse(ITypeSymbol returnType, SymbolSet symbols, PolicySymbols policy)
    {
        ITypeSymbol definition = returnType.OriginalDefinition;
        return SymbolEqualityComparer.Default.Equals(definition, policy.GenericTaskType)
               || SymbolEqualityComparer.Default.Equals(definition, policy.GenericValueTaskType)
               || SymbolEqualityComparer.Default.Equals(definition, symbols.RpcCallType);
    }

    private static IOperation? GetSingleValue(ILocalReferenceOperation reference, CancellationToken cancellationToken)
    {
        ILocalSymbol local = reference.Local;
        if (reference.SemanticModel is not { } model
            || local.DeclaringSyntaxReferences.Length != 1
            || local.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not VariableDeclaratorSyntax { Initializer: { } initializer } declarator
            || declarator.SyntaxTree != model.SyntaxTree)
        {
            return null;
        }

        SyntaxNode scope = declarator.SyntaxTree.GetRoot(cancellationToken);
        foreach (SyntaxNode ancestor in declarator.Ancestors())
        {
            if (ancestor is MemberDeclarationSyntax and not GlobalStatementSyntax)
            {
                scope = ancestor;
                break;
            }
        }

        foreach (SyntaxNode node in scope.DescendantNodes())
        {
            if (node is IdentifierNameSyntax identifier
                && identifier.Identifier.ValueText == local.Name
                && IsWritten(identifier)
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier, cancellationToken).Symbol, local))
            {
                return null;
            }
        }

        return model.GetOperation(initializer.Value, cancellationToken);
    }

    private static bool IsWritten(ExpressionSyntax expression)
    {
        // (a, b) = ... writes every element of the tuple on the left.
        while (expression.Parent is ParenthesizedExpressionSyntax
               || (expression.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax }))
        {
            expression = expression.Parent is ParenthesizedExpressionSyntax parenthesized
                ? parenthesized
                : (TupleExpressionSyntax)expression.Parent.Parent!;
        }

        return expression.Parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left == expression,
            ArgumentSyntax argument => argument.RefKindKeyword.IsKind(SyntaxKind.RefKeyword)
                                       || argument.RefKindKeyword.IsKind(SyntaxKind.OutKeyword),
            RefExpressionSyntax => true,
            _ => false
        };
    }
}
