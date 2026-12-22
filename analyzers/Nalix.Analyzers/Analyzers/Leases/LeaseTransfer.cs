// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Leases;

/// <summary>
/// The transfer functions of the lease flow analysis: what each operation does to the state of a lease, and which diagnostics
/// it raises. See <see cref="LeaseFlow"/> for the model.
/// </summary>
internal sealed class LeaseTransfer
{
    private readonly LeaseAliasGroups _groups;
    private readonly LeaseFlowReporter _reporter;
    private readonly INamedTypeSymbol _leaseType;
    private readonly string?[] _releaseDescription;

    // Per graph.
    private Dictionary<CaptureId, ISymbol?>? _captures;

    internal LeaseTransfer(LeaseAliasGroups groups, LeaseFlowReporter reporter, INamedTypeSymbol leaseType)
    {
        _groups = groups;
        _reporter = reporter;
        _leaseType = leaseType;
        _releaseDescription = new string?[groups.Count];
    }

    // Resolves the flow captures of the next graph. The states themselves belong to the caller.
    internal void Begin(ControlFlowGraph graph)
    {
        _captures = null;
        foreach (BasicBlock block in graph.Blocks)
        {
            foreach (IOperation operation in block.Operations)
            {
                foreach (IOperation descendant in operation.DescendantsAndSelf())
                {
                    if (descendant is not IFlowCaptureOperation capture)
                    {
                        continue;
                    }

                    // A capture can be filled from another capture ('a ?? b' copies the tested value).
                    IOperation value = capture.Value;
                    while (value is IConversionOperation conversion)
                    {
                        value = conversion.Operand;
                    }

                    ISymbol? symbol = value is IFlowCaptureReferenceOperation inner
                        ? (_captures is not null && _captures.TryGetValue(inner.Id, out ISymbol? copied) ? copied : null)
                        : LeaseAliasGroups.ReferencedSymbol(value);
                    if (symbol is not null && _groups.GroupOf(symbol) < 0)
                    {
                        symbol = null;
                    }

                    _captures ??= [];
                    if (_captures.TryGetValue(capture.Id, out ISymbol? known))
                    {
                        // 'a ?? b' and similar: the capture holds one of several values.
                        if (!SymbolEqualityComparer.Default.Equals(known, symbol))
                        {
                            _groups.Untrack(known);
                            _groups.Untrack(symbol);
                            _captures[capture.Id] = null;
                        }
                    }
                    else
                    {
                        _captures.Add(capture.Id, symbol);
                    }
                }
            }
        }
    }

    internal ISymbol? TrackedSymbol(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        ISymbol? symbol = operation switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFlowCaptureReferenceOperation capture when _captures is not null && _captures.TryGetValue(capture.Id, out ISymbol? captured) => captured,
            _ => null
        };

        return _groups.GroupOf(symbol) >= 0 ? symbol : null;
    }

    internal void Visit(IOperation operation, byte[] state)
    {
        foreach (IOperation child in operation.ChildOperations)
        {
            this.Visit(child, state);
        }

        switch (operation)
        {
            case ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation:
                this.VisitReference(operation, state);
                break;

            case IInvocationOperation invocation:
                this.VisitInvocation(invocation, state);
                break;

            case IObjectCreationOperation creation:
                this.VisitArguments(creation.Arguments, creation, state);
                break;

            case ISimpleAssignmentOperation assignment:
                this.VisitAssignment(assignment, state);
                break;

            default:
                break;
        }
    }

    private void VisitReference(IOperation reference, byte[] state)
    {
        if (this.TrackedSymbol(reference) is not { } symbol)
        {
            return;
        }

        int group = _groups.GroupOf(symbol);
        IOperation node = reference;
        IOperation? parent = node.Parent;
        while (parent is IConversionOperation)
        {
            node = parent;
            parent = parent.Parent;
        }

        switch (parent)
        {
            // Handled when the parent itself is visited, after all of its operands.
            case IArgumentOperation:
            case ISimpleAssignmentOperation:
            case IInvocationOperation invocation when ReferenceEquals(invocation.Instance, node)
                                                      && (LeaseSemantics.IsParameterlessDispose(invocation)
                                                          || invocation.TargetMethod.Name == "Retain"
                                                          || (_groups.Pooled && invocation.TargetMethod.Name == "Return" && invocation.Arguments.Length == 0)):
                return;

            // Neither reads the buffer nor hands the lease on.
            case IFlowCaptureOperation:
            case IIsNullOperation:
            case IIsPatternOperation:
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals }:
            case IExpressionStatementOperation:
                return;

            // The value of a return statement: checked here, handed to the caller by the block.
            case null:
                this.Use(symbol, group, reference, state);
                return;

            case IInvocationOperation member when ReferenceEquals(member.Instance, node):
            case IPropertyReferenceOperation:
            case IFieldReferenceOperation:
            case IEventReferenceOperation:
                this.Use(symbol, group, reference, state);
                return;

            default:
                // Anything else (a tuple, an array, an await, a method group...) may keep the lease.
                // A pooled object stays followed: only Return() ends its life.
                this.Use(symbol, group, reference, state);
                if (!_groups.Pooled)
                {
                    state[group] = LeaseStates.Escaped;
                }

                return;
        }
    }

    private void VisitInvocation(IInvocationOperation invocation, byte[] state)
    {
        if (_groups.Pooled)
        {
            this.VisitPooledInvocation(invocation, state);
            return;
        }

        if (this.TrackedSymbol(invocation.Instance) is { } receiver)
        {
            int group = _groups.GroupOf(receiver);
            if (invocation.TargetMethod.Name == "Retain")
            {
                // A second owner exists from here on; who releases which reference is not followed.
                state[group] = LeaseStates.Escaped;
            }
            else if (LeaseSemantics.IsParameterlessDispose(invocation))
            {
                this.Release(receiver, group, invocation, "disposed", state);
            }
        }

        if (invocation.TargetMethod.Name != "ReferenceEquals")
        {
            this.VisitArguments(invocation.Arguments, invocation, state);
        }
    }

    // Pooled mode: 'pool.Return(x)' and 'x.Return()' release x; every other call only uses it.
    private void VisitPooledInvocation(IInvocationOperation invocation, byte[] state)
    {
        bool returns = invocation.TargetMethod.Name == "Return";
        if (this.TrackedSymbol(invocation.Instance) is { } receiver)
        {
            int group = _groups.GroupOf(receiver);
            if (returns && invocation.Arguments.Length == 0)
            {
                this.Release(receiver, group, invocation, "returned to the pool", state);
            }
            else if (LeaseSemantics.IsParameterlessDispose(invocation) || invocation.TargetMethod.Name == "Retain")
            {
                // Skipped by VisitReference, which leaves these two to the lease rules.
                this.Use(receiver, group, invocation, state);
            }
        }

        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            if (this.TrackedSymbol(argument.Value) is not { } symbol)
            {
                continue;
            }

            int group = _groups.GroupOf(symbol);
            if (returns && argument.Parameter is { RefKind: RefKind.None })
            {
                this.Release(symbol, group, argument, "returned to the pool", state);
            }
            else if (invocation.TargetMethod.Name != "ReferenceEquals")
            {
                this.Use(symbol, group, argument, state);
            }
        }
    }

    private void VisitArguments(ImmutableArray<IArgumentOperation> arguments, IOperation call, byte[] state)
    {
        foreach (IArgumentOperation argument in arguments)
        {
            if (this.TrackedSymbol(argument.Value) is not { } symbol)
            {
                continue;
            }

            int group = _groups.GroupOf(symbol);
            IParameterSymbol? target = argument.Parameter;
            if (_groups.Pooled)
            {
                // A constructor argument: the new object holds a reference, the pool is not involved.
                this.Use(symbol, group, argument, state);
            }
            else if (target is null || target.RefKind is RefKind.Ref or RefKind.Out)
            {
                state[group] = LeaseStates.Escaped;
            }
            else if (LeaseSemantics.TakesOwnership(target, call, _leaseType))
            {
                this.Release(symbol, group, argument, $"passed to '{LeaseSemantics.GetCalleeName(call)}', which takes ownership (parameter '{target.Name}' is not [Borrowed])", state);
            }
            else
            {
                this.Use(symbol, group, argument, state);

                // A [Borrowed] parameter gives the lease back, and a guard such as ThrowIfNull only
                // looks at it. A delegate, a generic parameter, an 'object' or a method that returns bool may keep it.
                if (!LeaseSemantics.IsBorrowedParameter(target) && !IsGuardCall(call))
                {
                    state[group] = LeaseStates.Escaped;
                }
            }
        }
    }

    private static bool IsGuardCall(IOperation call)
        => call is IInvocationOperation invocation
           && (invocation.TargetMethod.Name.StartsWith("Throw", StringComparison.Ordinal)
               || invocation.TargetMethod.ContainingType?.Name == "Debug");

    private void VisitAssignment(ISimpleAssignmentOperation assignment, byte[] state)
    {
        ISymbol? target = this.TrackedSymbol(assignment.Target);
        ISymbol? source = this.TrackedSymbol(assignment.Value);
        int targetGroup = _groups.GroupOf(target);
        int sourceGroup = _groups.GroupOf(source);

        if (source is not null)
        {
            this.Use(source, sourceGroup, assignment.Value, state);
            if (target is null)
            {
                // Stored in a field, a property, an element or an out parameter.
                if (!_groups.Pooled)
                {
                    state[sourceGroup] = LeaseStates.Escaped;
                }

                return;
            }
        }

        if (target is null || targetGroup == sourceGroup)
        {
            return;
        }

        if (source is not null)
        {
            // Another name for a lease that is followed separately.
            state[targetGroup] = LeaseStates.Escaped;
            return;
        }

        if (OperationValues.IsNullValue(assignment.Value))
        {
            this.ReportOverwrite(target, targetGroup, assignment, state);
            state[targetGroup] = LeaseStates.Null;
            return;
        }

        IOperation value = assignment.Value;
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }

        if (value is IAwaitOperation awaited)
        {
            value = awaited.Operation;
        }

        if (_groups.Pooled || value is IInvocationOperation or IObjectCreationOperation)
        {
            this.ReportOverwrite(target, targetGroup, assignment, state);
            state[targetGroup] = LeaseStates.Owned;
        }
        else
        {
            // A field, a property, an element: whoever holds it owns it.
            state[targetGroup] = LeaseStates.Escaped;
        }
    }


    internal bool TryGetNullTest(IOperation? condition, out int group, out bool nullWhenTrue)
    {
        group = -1;
        nullWhenTrue = true;

        while (true)
        {
            switch (condition)
            {
                case IConversionOperation conversion:
                    condition = conversion.Operand;
                    continue;

                case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not:
                    nullWhenTrue = !nullWhenTrue;
                    condition = not.Operand;
                    continue;

                case IIsNullOperation isNull:
                    group = _groups.GroupOf(this.TrackedSymbol(isNull.Operand));
                    return group >= 0;

                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } binary:
                    IOperation? other = OperationValues.IsNullValue(binary.RightOperand) ? binary.LeftOperand
                        : OperationValues.IsNullValue(binary.LeftOperand) ? binary.RightOperand
                        : null;
                    if (binary.OperatorKind == BinaryOperatorKind.NotEquals)
                    {
                        nullWhenTrue = !nullWhenTrue;
                    }

                    group = _groups.GroupOf(this.TrackedSymbol(other));
                    return group >= 0;

                case IIsPatternOperation isPattern:
                    IPatternOperation pattern = isPattern.Pattern;
                    if (pattern is INegatedPatternOperation negated)
                    {
                        nullWhenTrue = !nullWhenTrue;
                        pattern = negated.Pattern;
                    }

                    if (pattern is not IConstantPatternOperation constant || !OperationValues.IsNullValue(constant.Value))
                    {
                        return false;
                    }

                    group = _groups.GroupOf(this.TrackedSymbol(isPattern.Value));
                    return group >= 0;

                default:
                    return false;
            }
        }
    }

    // 'ReferenceEquals(a, b)' or 'a == b' where a and b are names of the same followed lease.
    internal bool TryGetSameLeaseTest(IOperation? condition, byte[] state, out bool sameWhenTrue)
    {
        sameWhenTrue = true;
        while (true)
        {
            switch (condition)
            {
                case IConversionOperation conversion:
                    condition = conversion.Operand;
                    continue;

                case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not:
                    sameWhenTrue = !sameWhenTrue;
                    condition = not.Operand;
                    continue;

                case IInvocationOperation { TargetMethod: { Name: "ReferenceEquals", ContainingType.SpecialType: SpecialType.System_Object }, Arguments.Length: 2 } invocation:
                    return this.IsSameLease(invocation.Arguments[0].Value, invocation.Arguments[1].Value, state);

                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, OperatorMethod: null } binary:
                    if (binary.OperatorKind == BinaryOperatorKind.NotEquals)
                    {
                        sameWhenTrue = !sameWhenTrue;
                    }

                    return this.IsSameLease(binary.LeftOperand, binary.RightOperand, state);

                default:
                    return false;
            }
        }
    }

    private bool IsSameLease(IOperation left, IOperation right, byte[] state)
    {
        ISymbol? first = this.TrackedSymbol(left);
        ISymbol? second = this.TrackedSymbol(right);
        if (first is null || second is null || SymbolEqualityComparer.Default.Equals(first, second))
        {
            return false;
        }

        int group = _groups.GroupOf(first);

        // A null assigned to one of the names, or an escaped name, may no longer hold the lease.
        return group == _groups.GroupOf(second) && this.IsFollowed(group, state[group]) && (state[group] & LeaseStates.Null) == 0;
    }

    // ── Events ──────────────────────────────────────────────────────────

    private bool IsFollowed(int group, byte current)
        => !_groups.IsUntracked(group) && (current & LeaseStates.Escaped) == 0;

    private void Use(ISymbol symbol, int group, IOperation anchor, byte[] state)
    {
        byte current = state[group];
        if (!_groups.IsUsingResource(group) && this.IsFollowed(group, current) && (current & LeaseStates.Released) != 0)
        {
            if (_groups.Pooled)
            {
                _reporter.ReportPooled(anchor, symbol.Name, "used here", current);
            }
            else
            {
                _reporter.Report(DiagnosticDescriptors.BufferLeaseUsedAfterRelease, anchor, symbol.Name, this.Describe(group, current));
            }
        }
    }

    private void Release(ISymbol symbol, int group, IOperation anchor, string description, byte[] state)
    {
        if (_groups.IsUsingResource(group))
        {
            // The automatic Dispose at the end of the scope is the lowered, implicit one.
            if (!anchor.IsImplicit)
            {
                _reporter.Report(
                    DiagnosticDescriptors.BufferLeaseReleasedTwice,
                    anchor,
                    symbol.Name,
                    "declared with 'using' and is disposed automatically at the end of its scope");
            }

            return;
        }

        byte current = state[group];
        if (!this.IsFollowed(group, current))
        {
            return;
        }

        if ((current & LeaseStates.Released) != 0 && _groups.Pooled)
        {
            _reporter.ReportPooled(anchor, symbol.Name, "returned to the pool again here", current);
        }
        else if ((current & LeaseStates.Released) != 0)
        {
            _reporter.Report(DiagnosticDescriptors.BufferLeaseReleasedTwice, anchor, symbol.Name, this.Describe(group, current));
        }
        else if (current == LeaseStates.Borrowed && symbol is ILocalSymbol)
        {
            // The [Borrowed] parameter itself is reported by the signature-based check.
            _reporter.Report(DiagnosticDescriptors.BorrowedBufferLeaseReleased, anchor, symbol.Name, description + " through a local that aliases the borrowed parameter");
        }

        if ((current & LeaseStates.Borrowed) != 0)
        {
            return;
        }

        if (current != LeaseStates.Null)
        {
            _releaseDescription[group] ??= description;
            state[group] = LeaseStates.Released;
        }
    }

    private string Describe(int group, byte current)
    {
        string description = _releaseDescription[group] ?? "released";
        return (current & (LeaseStates.Owned | LeaseStates.Null)) != 0 ? description + " on another path" : description;
    }

    private void ReportOverwrite(ISymbol target, int group, IOperation assignment, byte[] state)
    {
        byte current = state[group];
        if (_groups.IsLeakTracked(group) && this.IsFollowed(group, current) && (current & (LeaseStates.Owned | LeaseStates.Released)) == LeaseStates.Owned)
        {
            _reporter.Report(DiagnosticDescriptors.PotentialBufferLeaseLeak, assignment, target.Name, null);
        }
    }

    internal void ReportLeaks(byte[] exit)
    {
        for (int i = 0; i < _groups.Count; i++)
        {
            if (_groups.Find(i) != i || !_groups.IsLeakTracked(i) || !this.IsFollowed(i, exit[i]) || (exit[i] & (LeaseStates.Owned | LeaseStates.Released)) != LeaseStates.Owned)
            {
                continue;
            }

            _reporter.ReportLeak(_groups.SymbolOf(i));
        }
    }
}
