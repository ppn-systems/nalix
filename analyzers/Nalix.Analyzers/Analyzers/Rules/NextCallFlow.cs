// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

// What follows a finally block: the rest of the branch that entered it, or the unwinding of an exception out of 'Unwinding'.
using Context = (int Parent, int Source, bool Conditional, int FinallyIndex, Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowRegion? Unwinding);

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>The paths of one control-flow graph through the calls of a middleware's <c>next</c> parameter (NALIX123).</summary>
/// <remarks>
/// A node is a block in a context. The context says what follows a finally block: the rest of the branch that entered it, or
/// the unwinding of an exception. Almost any block of a try region may throw.
/// </remarks>
internal sealed class NextCallFlow
{
    private const int MaxBlocks = 2048;
    private const int MaxContexts = 256;

    private readonly ControlFlowGraph _graph;
    private readonly IParameterSymbol _next;
    private readonly CancellationToken _cancellationToken;

    // The calls of each block, in evaluation order.
    private readonly List<SyntaxNode>?[] _blockCalls;

    // The blocks whose first act is to call 'next': whatever they throw, the call has begun.
    private readonly bool[] _startsWithCall;

    // A flow capture stands for 'next' when everything stored in it is 'next'.
    private readonly Dictionary<CaptureId, bool> _captures = [];

    private readonly List<Context> _contexts = [default];
    private readonly Dictionary<Context, int> _contextIds = [];
    private readonly List<Node> _nodes = [];
    private readonly Dictionary<long, int> _nodeIds = [];
    private bool _aborted;

    private NextCallFlow(ControlFlowGraph graph, IParameterSymbol next, CancellationToken cancellationToken)
    {
        _graph = graph;
        _next = next;
        _cancellationToken = cancellationToken;
        _blockCalls = new List<SyntaxNode>?[graph.Blocks.Length];
        _startsWithCall = new bool[graph.Blocks.Length];
    }

    /// <summary>The calls of <c>next</c> that the graph can reach.</summary>
    public HashSet<SyntaxNode> Calls { get; } = [];

    public static NextCallFlow? TryCreate(ControlFlowGraph graph, IParameterSymbol next, CancellationToken cancellationToken)
    {
        if (graph.Blocks.Length > MaxBlocks)
        {
            return null;
        }

        NextCallFlow flow = new(graph, next, cancellationToken);
        flow.CollectCalls();
        flow.Explore();
        return flow._aborted || flow.Calls.Count == 0 ? null : flow;
    }

    /// <summary>The calls that every path reaches after another call, or that can run again after themselves.</summary>
    public HashSet<SyntaxNode> FindRepeatedCalls()
    {
        bool[] called = this.FindNodesAlwaysCalled();
        bool[] reachedUncalled = new bool[_graph.Blocks.Length];
        for (int id = 0; id < _nodes.Count; id++)
        {
            reachedUncalled[_nodes[id].Block] |= !called[id];
        }

        HashSet<SyntaxNode> repeated = [];
        for (int ordinal = 0; ordinal < _blockCalls.Length; ordinal++)
        {
            if (_blockCalls[ordinal] is not { } calls || !this.Calls.Contains(calls[0]))
            {
                continue;
            }

            bool loops = this.CanReturnTo(ordinal);
            for (int i = 0; i < calls.Count; i++)
            {
                // A later call of the same block follows the earlier one.
                if (loops || i > 0 || !reachedUncalled[ordinal])
                {
                    _ = repeated.Add(calls[i]);
                }
            }
        }

        return repeated;
    }

    // For each node, whether every path to it has called 'next'.
    private bool[] FindNodesAlwaysCalled()
    {
        bool[] called = new bool[_nodes.Count];
        for (int i = 1; i < called.Length; i++)
        {
            called[i] = true;
        }

        Stack<int> pending = new();
        pending.Push(0);
        for (int i = 1; i < called.Length; i++)
        {
            pending.Push(i);
        }

        while (pending.Count > 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int id = pending.Pop();
            Node node = _nodes[id];
            bool exit = called[id] || _blockCalls[node.Block] is not null;
            foreach (Edge edge in node.Edges)
            {
                // An exception can leave the block before any of its calls, unless calling is the first thing it does.
                bool state = edge.Exceptional && !_startsWithCall[node.Block] ? called[id] : exit;
                if (!state && called[edge.Target])
                {
                    called[edge.Target] = false;
                    pending.Push(edge.Target);
                }
            }
        }

        return called;
    }

    private bool CanReturnTo(int ordinal)
    {
        bool[] seen = new bool[_nodes.Count];
        Stack<int> pending = new();
        foreach (Node node in _nodes)
        {
            if (node.Block == ordinal)
            {
                foreach (Edge edge in node.Edges)
                {
                    pending.Push(edge.Target);
                }
            }
        }

        while (pending.Count > 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int id = pending.Pop();
            if (seen[id])
            {
                continue;
            }

            seen[id] = true;
            if (_nodes[id].Block == ordinal)
            {
                return true;
            }

            foreach (Edge edge in _nodes[id].Edges)
            {
                pending.Push(edge.Target);
            }
        }

        return false;
    }

    private void CollectCalls()
    {
        Stack<(IOperation Operation, bool Visited)> pending = new();

        foreach (BasicBlock block in _graph.Blocks)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            int count = block.Operations.Length;
            for (int i = 0; i <= count; i++)
            {
                if ((i < count ? block.Operations[i] : block.BranchValue) is not { } root)
                {
                    continue;
                }

                // Post-order, which is evaluation order.
                pending.Push((root, false));
                while (pending.Count > 0)
                {
                    (IOperation operation, bool visited) = pending.Pop();
                    if (!visited)
                    {
                        pending.Push((operation, true));
                        int first = pending.Count;
                        foreach (IOperation child in operation.ChildOperations)
                        {
                            pending.Push((child, false));
                        }

                        Reverse(pending, pending.Count - first);
                    }
                    else if (operation is IFlowCaptureOperation capture)
                    {
                        bool isNext = this.IsNext(capture.Value);
                        _captures[capture.Id] = isNext && (!_captures.TryGetValue(capture.Id, out bool before) || before);
                    }
                    else if (operation is IInvocationOperation invocation && this.IsCall(invocation))
                    {
                        (_blockCalls[block.Ordinal] ??= []).Add(operation.Syntax);
                    }
                }
            }

            _startsWithCall[block.Ordinal] = this.StartsWithCall(block.Operations.Length > 0 ? block.Operations[0] : block.BranchValue);
        }
    }

    // Follows what is evaluated first.
    private bool StartsWithCall(IOperation? operation)
    {
        while (operation is not null)
        {
            if (operation is IInvocationOperation invocation && this.IsCall(invocation))
            {
                // An argument that does work of its own could throw before 'next' is entered.
                return invocation.Arguments.All(static argument => IsPlainValue(argument.Value));
            }

            operation = operation switch
            {
                IFlowCaptureOperation capture => capture.Value,
                IExpressionStatementOperation statement => statement.Operation,
                ISimpleAssignmentOperation { Target: ILocalReferenceOperation or IDiscardOperation } assignment => assignment.Value,
                IAwaitOperation await => await.Operation,
                IConversionOperation conversion => conversion.Operand,
                IInvocationOperation { Instance: { } instance } => instance,
                IInvocationOperation { Arguments.Length: > 0 } call => call.Arguments[0].Value,
                _ => null
            };
        }

        return false;
    }

    private static bool IsPlainValue(IOperation value)
    {
        Stack<IOperation> pending = new();
        pending.Push(value);
        while (pending.Count > 0)
        {
            IOperation current = pending.Pop();
            switch (current)
            {
                case ILiteralOperation or IDefaultValueOperation or ILocalReferenceOperation
                    or IParameterReferenceOperation or IInstanceReferenceOperation:
                    break;
                case IConversionOperation { OperatorMethod: null } conversion:
                    pending.Push(conversion.Operand);
                    break;
                case IFieldReferenceOperation or IPropertyReferenceOperation:
                    // The instance, and the arguments of an indexer.
                    foreach (IOperation child in current.ChildOperations)
                    {
                        pending.Push(child is IArgumentOperation argument ? argument.Value : child);
                    }

                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private bool IsCall(IInvocationOperation invocation)
        => invocation is { TargetMethod.MethodKind: MethodKind.DelegateInvoke, Instance: { } instance } && this.IsNext(instance);

    // True for the blocks that lowering 'next?.Invoke' leaves ahead of the call, and for empty ones, except a bare 'throw;'.
    private bool CannotThrow(BasicBlock block)
        => block.FallThroughSuccessor?.Semantics != ControlFlowBranchSemantics.Rethrow
            && block.ConditionalSuccessor?.Semantics != ControlFlowBranchSemantics.Rethrow
            && block.Operations.All(o => o is IFlowCaptureOperation capture && this.IsNext(capture.Value))
            && (block.BranchValue is null || (block.BranchValue is IIsNullOperation test && this.IsNext(test.Operand)));

    // Reverses the top 'count' entries, so that the first child is popped first.
    private static void Reverse(Stack<(IOperation Operation, bool Visited)> stack, int count)
    {
        if (count < 2)
        {
            return;
        }

        (IOperation, bool)[] top = new (IOperation, bool)[count];
        for (int i = 0; i < count; i++)
        {
            top[i] = stack.Pop();
        }

        for (int i = 0; i < count; i++)
        {
            stack.Push(top[i]);
        }
    }

    private bool IsNext(IOperation value)
    {
        while (value is IConversionOperation { OperatorMethod: null } conversion)
        {
            value = conversion.Operand;
        }

        return value switch
        {
            IParameterReferenceOperation reference => SymbolEqualityComparer.Default.Equals(reference.Parameter, _next),
            IFlowCaptureReferenceOperation reference => _captures.TryGetValue(reference.Id, out bool isNext) && isNext,
            _ => false
        };
    }

    // ── Graph of nodes ──────────────────────────────────────────────────

    private void Explore()
    {
        _ = this.NodeFor(0, 0);
        for (int id = 0; id < _nodes.Count && !_aborted; id++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            Node node = _nodes[id];
            BasicBlock block = _graph.Blocks[node.Block];
            if (_blockCalls[node.Block] is { } calls)
            {
                this.Calls.UnionWith(calls);
            }

            if (!this.CannotThrow(block))
            {
                this.Unwind(node.Edges, block.EnclosingRegion, node.Context, exceptional: true);
            }

            // A constant condition takes one of the two branches only. So does the null test of 'next?.Invoke':
            // 'next' is never null.
            bool? condition = block.BranchValue switch
            {
                { ConstantValue: { HasValue: true, Value: bool constant } } => constant,
                IIsNullOperation test when this.IsNext(test.Operand) => false,
                _ => null
            };
            bool? taken = block.ConditionKind == ControlFlowConditionKind.None || condition is null
                ? null
                : condition == (block.ConditionKind == ControlFlowConditionKind.WhenTrue);

            if (block.ConditionalSuccessor is { } conditional && taken != false)
            {
                this.Follow(node, block, conditional);
            }

            if (block.FallThroughSuccessor is { } fallThrough && taken != true)
            {
                this.Follow(node, block, fallThrough);
            }
        }
    }

    private void Follow(Node node, BasicBlock source, ControlFlowBranch branch)
    {
        if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
        {
            this.LeaveFinally(node, source);
        }
        else if (branch.FinallyRegions.Length > 0)
        {
            int context = this.ContextFor((node.Context, source.Ordinal, branch.IsConditionalSuccessor, 0, null));
            this.AddEdge(node.Edges, branch.FinallyRegions[0].FirstBlockOrdinal, context, exceptional: false);
        }
        else if (branch.Destination is { } destination)
        {
            this.AddEdge(node.Edges, destination.Ordinal, node.Context, exceptional: false);
        }
    }

    private void LeaveFinally(Node node, BasicBlock source)
    {
        // The same branch ends a filter that is false; the handlers further out are already successors.
        ControlFlowRegion? region = source.EnclosingRegion;
        while (region is not null && region.Kind is not (ControlFlowRegionKind.Finally or ControlFlowRegionKind.Filter))
        {
            region = region.EnclosingRegion;
        }

        if (region is not { Kind: ControlFlowRegionKind.Finally } || node.Context == 0)
        {
            return;
        }

        Context context = _contexts[node.Context];
        if (context.Unwinding is { } unwinding)
        {
            this.Unwind(node.Edges, unwinding, context.Parent, exceptional: false);
            return;
        }

        BasicBlock from = _graph.Blocks[context.Source];
        ControlFlowBranch origin = (context.Conditional ? from.ConditionalSuccessor : from.FallThroughSuccessor)!;
        int index = context.FinallyIndex + 1;
        if (index < origin.FinallyRegions.Length)
        {
            int next = this.ContextFor((context.Parent, context.Source, context.Conditional, index, null));
            this.AddEdge(node.Edges, origin.FinallyRegions[index].FirstBlockOrdinal, next, exceptional: false);
        }
        else if (origin.Destination is { } destination)
        {
            this.AddEdge(node.Edges, destination.Ordinal, context.Parent, exceptional: false);
        }
    }

    // Adds the successors of an exception thrown in 'region': the catches around it, up to the first finally block or a
    // catch of every exception.
    private void Unwind(List<Edge> edges, ControlFlowRegion? region, int context, bool exceptional)
    {
        for (; region?.EnclosingRegion is { } parent; region = parent)
        {
            // What a filter throws is swallowed, and the filter counts as false.
            if (region.Kind == ControlFlowRegionKind.Filter)
            {
                return;
            }

            if (region.Kind == ControlFlowRegionKind.Finally)
            {
                context = _contexts[context].Parent;
            }
            else if (region.Kind == ControlFlowRegionKind.Try && parent.Kind == ControlFlowRegionKind.TryAndCatch)
            {
                bool caughtAll = false;
                foreach (ControlFlowRegion nested in parent.NestedRegions)
                {
                    if (nested.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.FilterAndHandler)
                    {
                        this.AddEdge(edges, nested.FirstBlockOrdinal, context, exceptional);
                        caughtAll |= nested.Kind == ControlFlowRegionKind.Catch && CatchesEverything(nested.ExceptionType);
                    }
                }

                if (caughtAll)
                {
                    return;
                }
            }
            else if (region.Kind == ControlFlowRegionKind.Try && parent.Kind == ControlFlowRegionKind.TryAndFinally)
            {
                int unwinding = this.ContextFor((context, 0, false, 0, parent));
                this.AddEdge(edges, parent.NestedRegions[1].FirstBlockOrdinal, unwinding, exceptional);
                return;
            }
        }
    }

    private static bool CatchesEverything(ITypeSymbol? type)
        => type is { SpecialType: SpecialType.System_Object }
            or { Name: "Exception", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } };

    private void AddEdge(List<Edge> edges, int block, int context, bool exceptional)
        => edges.Add(new Edge(this.NodeFor(block, context), exceptional));

    private int NodeFor(int block, int context)
    {
        long key = ((long)context << 32) | (uint)block;
        if (!_nodeIds.TryGetValue(key, out int id))
        {
            id = _nodes.Count;
            _nodes.Add(new Node(block, context, []));
            _nodeIds.Add(key, id);
        }

        return id;
    }

    private int ContextFor(Context context)
    {
        if (!_contextIds.TryGetValue(context, out int id))
        {
            if (_contexts.Count >= MaxContexts)
            {
                _aborted = true;
                return 0;
            }

            id = _contexts.Count;
            _contexts.Add(context);
            _contextIds.Add(context, id);
        }

        return id;
    }

    private readonly struct Node(int block, int context, List<Edge> edges)
    {
        public int Block { get; } = block;

        public int Context { get; } = context;

        public List<Edge> Edges { get; } = edges;
    }

    private readonly struct Edge(int target, bool exceptional)
    {
        public int Target { get; } = target;

        public bool Exceptional { get; } = exceptional;
    }
}
