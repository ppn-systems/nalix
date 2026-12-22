// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Nalix.Analyzers.Analyzers.Leases;

/// <summary>
/// NALIX039, NALIX108, NALIX109, NALIX110 and NALIX121: flow-sensitive lease ownership. This class walks the control-flow graph
/// to a fixpoint; <see cref="LeaseAliasGroups"/> says which variables are followed, <see cref="LeaseTransfer"/> what each
/// operation does to them.
/// </summary>
// Runs a forward data-flow analysis over the method's control-flow graph. Every lease-typed
// local and owning parameter has a set of possible states at each point (null, owned, released,
// borrowed, escaped). States are joined where paths meet, so a lease that is released on only one
// of two paths is "possibly released" afterwards, as a moved value is in Rust.
//
//   * Variables that are assigned from one another and share a single source are one alias group:
//     releasing one releases all of them.
//   * A release or use of a possibly released lease is NALIX108 / NALIX109.
//   * A lease that is certainly still owned where the method returns, or where its variable is
//     overwritten, is NALIX039.
//   * Releasing a local that aliases a [Borrowed] parameter is NALIX110.
//
// What the analysis cannot follow (a lease stored in a field, passed by ref, to a delegate or a
// generic parameter, captured by a lambda, retained) makes the lease "escaped": nothing more is
// reported for it. Exception edges are approximated: a catch block starts from every state that
// was reached before a statement of its try block.
internal sealed class LeaseFlow
{
    private const int MaxBlocks = 2048;
    private const int MaxContexts = 256;

    private readonly CancellationToken _cancellationToken;
    private readonly LeaseAliasGroups _groups;
    private readonly LeaseFlowReporter _reporter;
    private readonly LeaseTransfer _transfer;

    // Per graph.
    private ControlFlowGraph _graph = null!;
    private readonly Dictionary<int, byte[]> _states = [];
    private readonly Queue<int> _worklist = new();
    private readonly List<long> _contexts = [];
    private readonly Dictionary<long, int> _contextIds = [];
    private int[]?[] _handlers = [];
    private bool _aborted;

    private LeaseFlow(OperationBlockAnalysisContext context, INamedTypeSymbol leaseType, LeaseAliasGroups groups)
    {
        _cancellationToken = context.CancellationToken;
        _groups = groups;
        _reporter = new LeaseFlowReporter(context);
        _transfer = new LeaseTransfer(groups, _reporter, leaseType);
    }

    internal static void AnalyzeLeaseFlow(OperationBlockAnalysisContext context, INamedTypeSymbol leaseType, INamedTypeSymbol? poolableType)
    {
        RunLeaseFlow(context, leaseType, poolableType: null);

        // The same analysis for any other pooled object: Return() is its only release (NALIX121).
        if (poolableType is not null)
        {
            RunLeaseFlow(context, leaseType, poolableType);
        }
    }

    private static void RunLeaseFlow(OperationBlockAnalysisContext context, INamedTypeSymbol leaseType, INamedTypeSymbol? poolableType)
    {
        if (LeaseAliasGroups.TryCreate(context, leaseType, poolableType) is not { } groups)
        {
            return;
        }

        LeaseFlow flow = new(context, leaseType, groups);
        ControlFlowGraph? previous = null;
        foreach (IOperation root in context.OperationBlocks)
        {
            if (root is not IBlockOperation)
            {
                continue;
            }

            ControlFlowGraph graph = context.GetControlFlowGraph(root);
            if (ReferenceEquals(graph, previous) || graph.Blocks.Length > MaxBlocks)
            {
                continue;
            }

            previous = graph;
            flow.Run(graph);
        }
    }

    // ── Fixpoint ────────────────────────────────────────────────────────

    private void Run(ControlFlowGraph graph)
    {
        _graph = graph;
        _states.Clear();
        _worklist.Clear();
        _contexts.Clear();
        _contextIds.Clear();
        _contexts.Add(0);
        _aborted = false;
        _reporter.Enabled = false;

        _transfer.Begin(graph);
        this.CollectHandlers();

        int groups = _groups.Count;
        byte[] entry = new byte[groups];
        for (int i = 0; i < groups; i++)
        {
            // A pooled object is live wherever it comes from; a lease local starts unassigned.
            entry[i] = _groups.Pooled ? LeaseStates.Owned : LeaseStates.Null;
        }

        foreach (KeyValuePair<ISymbol, int> pair in _groups.Members)
        {
            if (pair.Key is IParameterSymbol parameter)
            {
                byte state = !_groups.Pooled && LeaseSemantics.IsBorrowedParameter(parameter) ? LeaseStates.Borrowed : LeaseStates.Owned;
                if (parameter.NullableAnnotation == NullableAnnotation.Annotated)
                {
                    state |= LeaseStates.Null;
                }

                entry[_groups.Find(pair.Value)] = state;
            }
        }

        this.Join(0, 0, entry);

        while (_worklist.Count > 0 && !_aborted)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            this.Process(_worklist.Dequeue());
        }

        if (_aborted)
        {
            return;
        }

        // The states are final: walk every reached block once more and report.
        _reporter.Enabled = true;
        List<int> keys = [.. _states.Keys];
        keys.Sort();
        foreach (int key in keys)
        {
            this.Process(key);
        }
    }

    private void Process(int key)
    {
        int blockCount = _graph.Blocks.Length;
        BasicBlock block = _graph.Blocks[key % blockCount];
        int contextId = key / blockCount;
        byte[] state = (byte[])_states[key].Clone();

        foreach (IOperation operation in block.Operations)
        {
            if (MayThrow(operation))
            {
                this.FlowToHandlers(block, contextId, state);
            }

            _transfer.Visit(operation, state);
        }

        ControlFlowBranch? fallThrough = block.FallThroughSuccessor;
        if (block.BranchValue is { } branchValue)
        {
            if (MayThrow(branchValue))
            {
                this.FlowToHandlers(block, contextId, state);
            }

            _transfer.Visit(branchValue, state);

            if (fallThrough?.Semantics == ControlFlowBranchSemantics.Return
                && _transfer.TrackedSymbol(branchValue) is { } returned
                && _groups.GroupOf(returned) is int returnedGroup and >= 0)
            {
                // Returned to the caller, who is the new owner.
                state[returnedGroup] = _groups.Pooled ? state[returnedGroup] : LeaseStates.Escaped;
            }
        }

        if (block.ConditionKind != ControlFlowConditionKind.None && block.ConditionalSuccessor is { } conditional)
        {
            bool takenWhen = block.ConditionKind == ControlFlowConditionKind.WhenTrue;
            bool refines = _transfer.TryGetNullTest(block.BranchValue, out int group, out bool nullWhenTrue);

            // Two names of one alias group hold the same lease, so a branch taken only when they
            // differ cannot run.
            bool sameWhenTrue = false;
            bool sameLease = !refines && _transfer.TryGetSameLeaseTest(block.BranchValue, state, out sameWhenTrue);

            if (!sameLease || sameWhenTrue == takenWhen)
            {
                this.Follow(conditional, block, contextId, refines ? Refine(state, group, nullWhenTrue == takenWhen) : state);
            }

            if (fallThrough is not null && (!sameLease || sameWhenTrue != takenWhen))
            {
                this.Follow(fallThrough, block, contextId, refines ? Refine(state, group, nullWhenTrue != takenWhen) : state);
            }
        }
        else if (fallThrough is not null)
        {
            this.Follow(fallThrough, block, contextId, state);
        }
    }

    private static byte[] Refine(byte[] state, int group, bool isNull)
    {
        byte[] refined = (byte[])state.Clone();
        byte current = refined[group];
        if ((current & LeaseStates.Escaped) == 0)
        {
            refined[group] = isNull ? LeaseStates.Null : (byte)(current & ~LeaseStates.Null);
        }

        return refined;
    }

    // A finally block runs once per branch that leaves its try block. Each such run is a context,
    // so the state after the finally block returns only to the branch it came from.
    private void Follow(ControlFlowBranch branch, BasicBlock source, int contextId, byte[] state)
    {
        if (branch.Semantics is ControlFlowBranchSemantics.Throw
            or ControlFlowBranchSemantics.Rethrow
            or ControlFlowBranchSemantics.Error
            or ControlFlowBranchSemantics.None)
        {
            return;
        }

        if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
        {
            if (contextId == 0)
            {
                // The finally block was entered by an exception, which is not followed.
                return;
            }

            long entered = _contexts[contextId];
            int parentContext = (int)(entered >> 40);
            BasicBlock from = _graph.Blocks[(int)((entered >> 12) & 0xFFFFFFF)];
            ControlFlowBranch? origin = ((entered >> 11) & 1) == 1 ? from.ConditionalSuccessor : from.FallThroughSuccessor;
            int index = (int)(entered & 0x7FF);

            // Only the last block of the finally region this context runs ends the run.
            if (origin is null || source.Ordinal != origin.FinallyRegions[index].LastBlockOrdinal)
            {
                return;
            }

            if (index + 1 < origin.FinallyRegions.Length)
            {
                int next = this.ContextFor(parentContext, from.Ordinal, origin.IsConditionalSuccessor, index + 1);
                this.Join(origin.FinallyRegions[index + 1].FirstBlockOrdinal, next, state);
            }
            else if (origin.Destination is { } target)
            {
                this.Join(target.Ordinal, parentContext, state);
            }

            return;
        }

        if (branch.FinallyRegions.Length > 0)
        {
            int first = this.ContextFor(contextId, source.Ordinal, branch.IsConditionalSuccessor, 0);
            this.Join(branch.FinallyRegions[0].FirstBlockOrdinal, first, state);
        }
        else if (branch.Destination is { } destination)
        {
            this.Join(destination.Ordinal, contextId, state);
        }
    }

    private int ContextFor(int parentContext, int sourceOrdinal, bool conditional, int finallyIndex)
    {
        long key = ((long)parentContext << 40) | ((long)sourceOrdinal << 12) | (conditional ? 1L << 11 : 0L) | (uint)finallyIndex;
        if (!_contextIds.TryGetValue(key, out int id))
        {
            if (_contexts.Count >= MaxContexts || finallyIndex > 0x7FF)
            {
                _aborted = true;
                return 0;
            }

            id = _contexts.Count;
            _contexts.Add(key);
            _contextIds.Add(key, id);
        }

        return id;
    }

    private void Join(int blockOrdinal, int contextId, byte[] state)
    {
        if (_aborted)
        {
            return;
        }

        if (_reporter.Enabled)
        {
            // The states are final. Each branch into the exit block is one way to leave the
            // method: a lease that is certainly still owned there is never released.
            if (blockOrdinal == _graph.Blocks.Length - 1 && contextId == 0)
            {
                _transfer.ReportLeaks(state);
            }

            return;
        }

        int key = blockOrdinal + (contextId * _graph.Blocks.Length);
        if (!_states.TryGetValue(key, out byte[]? existing))
        {
            _states.Add(key, (byte[])state.Clone());
            _worklist.Enqueue(key);
            return;
        }

        bool changed = false;
        for (int i = 0; i < existing.Length; i++)
        {
            byte merged = (byte)(existing[i] | state[i]);
            if (merged != existing[i])
            {
                existing[i] = merged;
                changed = true;
            }
        }

        if (changed)
        {
            _worklist.Enqueue(key);
        }
    }

    // False for statements that only move values around, so that a release directly before a
    // 'return' is not seen by the catch blocks as "released, then something threw".
    private static bool MayThrow(IOperation operation)
    {
        switch (operation)
        {
            case ILiteralOperation or ILocalReferenceOperation or IParameterReferenceOperation or IFlowCaptureReferenceOperation
                or IDefaultValueOperation or IInstanceReferenceOperation or IIsNullOperation or IFlowCaptureOperation
                or IExpressionStatementOperation or IDiscardOperation:
                break;

            case IConversionOperation { OperatorMethod: null, IsChecked: false }:
            case IFieldReferenceOperation { Instance: null }:
            case IPropertyReferenceOperation { Instance: null }:
            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation or IParameterReferenceOperation or IDiscardOperation }:
            case IUnaryOperation { OperatorMethod: null }:
                break;

            default:
                return true;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            if (MayThrow(child))
            {
                return true;
            }
        }

        return false;
    }

    private void FlowToHandlers(BasicBlock block, int contextId, byte[] state)
    {
        if (_reporter.Enabled || _handlers[block.Ordinal] is not { } handlers)
        {
            return;
        }

        foreach (int handler in handlers)
        {
            this.Join(handler, contextId, state);
        }
    }

    private void CollectHandlers()
    {
        _handlers = new int[]?[_graph.Blocks.Length];
        List<int> found = [];
        foreach (BasicBlock block in _graph.Blocks)
        {
            found.Clear();
            for (ControlFlowRegion? region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region.Kind != ControlFlowRegionKind.Try || region.EnclosingRegion is not { Kind: ControlFlowRegionKind.TryAndCatch } tryAndCatch)
                {
                    continue;
                }

                foreach (ControlFlowRegion nested in tryAndCatch.NestedRegions)
                {
                    if (nested.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.FilterAndHandler)
                    {
                        found.Add(nested.FirstBlockOrdinal);
                    }
                }
            }

            if (found.Count > 0)
            {
                _handlers[block.Ordinal] = [.. found];
            }
        }
    }
}
