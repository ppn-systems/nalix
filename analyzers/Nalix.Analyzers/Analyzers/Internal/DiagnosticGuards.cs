// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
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

    /// <summary>
    /// True when the operation runs only because <c>IsEnabled</c> returned true: it is in the branch of an <c>if</c> or
    /// conditional that the enabled level selects. Unlike <see cref="IsInsideIsEnabledGuard"/>, the condition itself,
    /// the other branch and the body of a negated test do not count.
    /// </summary>
    internal static bool IsInsideEnabledBranch(IOperation operation)
    {
        IOperation child = operation;
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is IConditionalOperation conditional
                && ((conditional.WhenTrue == child && IsEnabledTest(conditional.Condition))
                    || (conditional.WhenFalse == child && IsDisabledTest(conditional.Condition))))
            {
                return true;
            }

            child = current;
        }

        return false;
    }

    private static bool IsEnabledTest(IOperation condition) => IsEnabledTest(condition, followLocals: true);

    // True when the condition can only hold if IsEnabled returned true. A guard local's initializer is read without
    // following further locals: in code being typed, a local can refer to itself.
    private static bool IsEnabledTest(IOperation condition, bool followLocals)
        => OperationValues.UnwrapConversions(condition) switch
        {
            IInvocationOperation invocation => invocation.TargetMethod.Name == "IsEnabled",

            // x?.IsEnabled(..)
            IConditionalAccessOperation access => IsEnabledTest(access.WhenNotNull, followLocals),

            // x?.IsEnabled(..) == true
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals } binary
                => (IsTrue(binary.RightOperand) && IsEnabledTest(binary.LeftOperand, followLocals))
                    || (IsTrue(binary.LeftOperand) && IsEnabledTest(binary.RightOperand, followLocals)),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } binary
                => IsEnabledTest(binary.LeftOperand, followLocals) || IsEnabledTest(binary.RightOperand, followLocals),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } binary
                => IsEnabledTest(binary.LeftOperand, followLocals) && IsEnabledTest(binary.RightOperand, followLocals),
            ILocalReferenceOperation reference when followLocals
                => IsGuardLocal(reference.Local, reference, static value => IsEnabledTest(value, followLocals: false)),
            _ => false
        };

    private static bool IsDisabledTest(IOperation condition)
        => OperationValues.UnwrapConversions(condition) is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } negation
            && IsEnabledTest(negation.Operand);

    private static bool IsTrue(IOperation operation)
        => OperationValues.UnwrapConversions(operation).ConstantValue is { HasValue: true, Value: true };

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
            ILocalReferenceOperation reference => IsGuardLocal(reference.Local, context, ContainsIsEnabledInvocation),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } binary
                => TestsGuardLocal(binary.LeftOperand, context) || TestsGuardLocal(binary.RightOperand, context),
            _ => false
        };
    }

    private static bool IsGuardLocal(ILocalSymbol local, IOperation context, Func<IOperation, bool> isGuardValue)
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
                    initializedByIsEnabled = initializer is not null && isGuardValue(initializer.Value);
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
