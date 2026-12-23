// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>Recognizes code that only runs when a diagnostic event is enabled.</summary>
internal static class DiagnosticGuards
{
    /// <summary>
    /// True when the operation is inside an <c>if</c> or conditional whose condition calls <c>IsEnabled</c>, or
    /// inside its true branch when the condition tests a local that is written only by an initializer calling
    /// <c>IsEnabled</c>.
    /// </summary>
    internal static bool IsInsideIsEnabledGuard(IOperation operation)
    {
        IOperation child = operation;
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IConditionalOperation conditional
                && (ContainsIsEnabledInvocation(conditional.Condition)
                    || (conditional.WhenTrue == child && TestsGuardLocal(conditional.Condition, conditional))))
            {
                return true;
            }

            child = current;
        }

        return false;
    }

    private static bool ContainsIsEnabledInvocation(IOperation operation)
    {
        if (operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name == "IsEnabled")
        {
            return true;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            if (ContainsIsEnabledInvocation(child))
            {
                return true;
            }
        }

        return false;
    }

    // Looks through && and || only, so a negated local is not taken for a guard.
    private static bool TestsGuardLocal(IOperation condition, IOperation context)
    {
        condition = OperationValues.UnwrapConversions(condition);

        return condition switch
        {
            ILocalReferenceOperation reference => IsGuardLocal(reference.Local, context),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } binary
                => TestsGuardLocal(binary.LeftOperand, context) || TestsGuardLocal(binary.RightOperand, context),
            _ => false
        };
    }

    private static bool IsGuardLocal(ILocalSymbol local, IOperation context)
    {
        // A ref local is an alias: what it reads can change without a write to it.
        if (local.RefKind != RefKind.None)
        {
            return false;
        }

        IOperation root = context;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        bool initializedByIsEnabled = false;
        foreach (IOperation operation in root.Descendants())
        {
            switch (operation)
            {
                case IVariableDeclaratorOperation declarator when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local):
                    IVariableInitializerOperation? initializer = declarator.GetVariableInitializer();
                    initializedByIsEnabled = initializer is not null && ContainsIsEnabledInvocation(initializer.Value);
                    break;

                case ILocalReferenceOperation reference
                    when SymbolEqualityComparer.Default.Equals(reference.Local, local) && IsWrite(reference):
                    return false;

                default:
                    break;
            }
        }

        return initializedByIsEnabled;
    }

    private static bool IsWrite(IOperation reference)
    {
        IOperation current = reference;

        // (a, b) = ...
        while (current.Parent is ITupleOperation tuple)
        {
            current = tuple;
        }

        return current.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target == current
                || assignment is ISimpleAssignmentOperation { IsRef: true },
            IArgumentOperation argument => argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out,
            IVariableInitializerOperation { Parent: IVariableDeclaratorOperation alias } => alias.Symbol.RefKind == RefKind.Ref,
            IAddressOfOperation => true,
            _ => false
        };
    }
}
