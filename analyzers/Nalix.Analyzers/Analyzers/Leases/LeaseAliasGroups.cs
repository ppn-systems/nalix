// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;

namespace Nalix.Analyzers.Analyzers.Leases;

/// <summary>
/// The lease-typed locals and parameters of one method, grouped by the lease they refer to. Variables that are assigned from
/// one another and share a single source are one alias group, and each group has one state.
/// </summary>
internal sealed class LeaseAliasGroups
{
    private readonly ISymbol _owningSymbol;
    private readonly INamedTypeSymbol _leaseType;

    // Non-null in pooled mode: the analysis follows IPoolable objects that are not leases.
    private readonly INamedTypeSymbol? _poolableType;

    // Symbol -> alias group. Each group has one state.
    private readonly Dictionary<ISymbol, int> _groupOf = new(SymbolEqualityComparer.Default);
    private readonly List<ISymbol> _groupSymbol = [];
    private readonly List<int> _parent = [];
    private readonly List<int> _sources = [];
    private readonly List<bool> _untracked = [];
    private readonly List<bool> _usingResource = [];
    private bool[] _leakTracked = [];

    // Recorded as a pending pair: groups are merged in Seal(), once every source is counted.
    private readonly List<int> _unions = [];

    private LeaseAliasGroups(ISymbol owningSymbol, INamedTypeSymbol leaseType, INamedTypeSymbol? poolableType)
    {
        _owningSymbol = owningSymbol;
        _leaseType = leaseType;
        _poolableType = poolableType;
    }

    internal bool Pooled => _poolableType is not null;

    internal int Count => _groupSymbol.Count;

    // Every followed symbol with its group before merging; pass the group to Find.
    internal Dictionary<ISymbol, int> Members => _groupOf;

    internal ISymbol SymbolOf(int group) => _groupSymbol[group];

    internal bool IsUntracked(int group) => _untracked[group];

    internal bool IsUsingResource(int group) => _usingResource[group];

    internal bool IsLeakTracked(int group) => _leakTracked[group];

    private bool IsTrackedType(ITypeSymbol type)
        => _poolableType is null
            ? LeaseSemantics.IsLeaseType(type, _leaseType)
            : LeaseSemantics.IsLeaseType(type, _poolableType) && !LeaseSemantics.IsLeaseType(type, _leaseType);

    internal static LeaseAliasGroups? TryCreate(OperationBlockAnalysisContext context, INamedTypeSymbol leaseType, INamedTypeSymbol? poolableType)
    {
        LeaseAliasGroups groups = new(context.OwningSymbol, leaseType, poolableType);

        if (context.OwningSymbol is IMethodSymbol method)
        {
            // A method that returns bool keeps its lease parameters only on success, so leaving
            // one unreleased is not a leak.
            bool conditional = !groups.Pooled && method.ReturnType.SpecialType == SpecialType.System_Boolean;
            foreach (IParameterSymbol parameter in method.Parameters)
            {
                if (parameter.RefKind == RefKind.None && groups.IsTrackedType(parameter.Type))
                {
                    int group = groups.GroupFor(parameter);
                    groups._sources[group]++;
                    groups._untracked[group] |= conditional;
                }
            }
        }

        foreach (IOperation root in context.OperationBlocks)
        {
            foreach (IOperation operation in root.DescendantsAndSelf())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                groups.Collect(operation);
            }
        }

        return groups._groupSymbol.Count == 0 ? null : groups.Seal();
    }

    private int GroupFor(ISymbol symbol)
    {
        if (!_groupOf.TryGetValue(symbol, out int group))
        {
            group = _groupSymbol.Count;
            _groupOf.Add(symbol, group);
            _groupSymbol.Add(symbol);
            _parent.Add(group);
            _sources.Add(0);
            _untracked.Add(false);
            _usingResource.Add(false);
        }

        return group;
    }

    internal int Find(int group)
    {
        while (_parent[group] != group)
        {
            group = _parent[group] = _parent[_parent[group]];
        }

        return group;
    }

    // A lease-typed local or by-value parameter that belongs to the analyzed method itself.
    private bool IsTrackable(ISymbol? symbol)
    {
        ITypeSymbol? type = symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol { RefKind: RefKind.None } parameter => parameter.Type,
            _ => null
        };

        return type is not null
               && this.IsTrackedType(type)
               && SymbolEqualityComparer.Default.Equals(symbol!.ContainingSymbol, _owningSymbol);
    }

    internal static ISymbol? ReferencedSymbol(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        return operation switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            _ => null
        };
    }

    private void Collect(IOperation operation)
    {
        switch (operation)
        {
            case IVariableDeclaratorOperation declarator when this.IsTrackable(declarator.Symbol):
                this.CollectDefinition(declarator.Symbol, declarator.GetVariableInitializer()?.Value);
                break;

            case ISimpleAssignmentOperation assignment when ReferencedSymbol(assignment.Target) is { } target && this.IsTrackable(target):
                this.CollectDefinition(target, assignment.Value);
                break;

            case IDeclarationPatternOperation { DeclaredSymbol: { } declared } pattern when this.IsTrackable(declared):
                // 'x is Lease y' makes y another name for x; any other pattern source is not followed.
                if (pattern.Parent is IIsPatternOperation isPattern
                    && ReferencedSymbol(isPattern.Value) is { } matched
                    && this.IsTrackable(matched))
                {
                    this.Union(declared, matched);
                }
                else
                {
                    _untracked[this.GroupFor(declared)] = !this.Pooled;
                }

                break;

            case IDeclarationExpressionOperation declaration when ReferencedSymbol(declaration.Expression) is { } outLocal && this.IsTrackable(outLocal):
                _untracked[this.GroupFor(outLocal)] = !this.Pooled;
                break;

            case IForEachLoopOperation forEach:
                foreach (ILocalSymbol local in forEach.Locals)
                {
                    if (this.IsTrackable(local))
                    {
                        _untracked[this.GroupFor(local)] = !this.Pooled;
                    }
                }

                break;

            case IUsingDeclarationOperation usingDeclaration:
                this.CollectUsing(usingDeclaration.DeclarationGroup);
                break;

            case IUsingOperation { Resources: IVariableDeclarationGroupOperation resources }:
                this.CollectUsing(resources);
                break;

            case ILocalReferenceOperation or IParameterReferenceOperation:
                ISymbol? symbol = ReferencedSymbol(operation);
                if (symbol is not null && this.IsTrackable(symbol))
                {
                    int group = this.GroupFor(symbol);

                    // The order in which a lambda or local function runs is unknown.
                    if (!SymbolEqualityComparer.Default.Equals(LeaseSemantics.GetEnclosingFunction(operation, _owningSymbol), _owningSymbol))
                    {
                        _untracked[group] = true;
                    }
                }

                break;

            default:
                break;
        }
    }

    private void CollectDefinition(ISymbol target, IOperation? value)
    {
        int group = this.GroupFor(target);
        if (value is null || OperationValues.IsNullValue(value))
        {
            return;
        }

        if (ReferencedSymbol(value) is { } source && this.IsTrackable(source))
        {
            this.Union(target, source);
            return;
        }

        _sources[group]++;
    }

    private void CollectUsing(IVariableDeclarationGroupOperation group)
    {
        foreach (IVariableDeclarationOperation declaration in group.Declarations)
        {
            foreach (IVariableDeclaratorOperation declarator in declaration.Declarators)
            {
                if (this.IsTrackable(declarator.Symbol))
                {
                    _usingResource[this.GroupFor(declarator.Symbol)] = true;
                }
            }
        }
    }

    private void Union(ISymbol a, ISymbol b)
    {
        _unions.Add(this.GroupFor(a));
        _unions.Add(this.GroupFor(b));
    }

    private LeaseAliasGroups Seal()
    {
        int count = _groupSymbol.Count;
        for (int i = 0; i < _unions.Count; i += 2)
        {
            int a = this.Find(_unions[i]);
            int b = this.Find(_unions[i + 1]);
            if (a != b)
            {
                _parent[b] = a;
            }
        }

        int[] roots = new int[count];
        int[] sources = new int[count];
        int[] members = new int[count];
        bool[] untracked = new bool[count];
        bool[] usingResource = new bool[count];
        for (int i = 0; i < count; i++)
        {
            int root = roots[i] = this.Find(i);
            sources[root] += _sources[i];
            members[root]++;
            untracked[root] |= _untracked[i];
            usingResource[root] |= _usingResource[i];
        }

        _leakTracked = new bool[count];
        for (int i = 0; i < count; i++)
        {
            int root = roots[i];
            if (members[root] > 1 && sources[root] > 1)
            {
                // The names do not always refer to the same lease, so each is followed on its
                // own and none of them can prove a leak.
                _parent[i] = i;
                continue;
            }

            _parent[i] = root;
            // A pooled object in a 'using' is released by its own Dispose, which is not followed.
            _untracked[i] = untracked[root] || (this.Pooled && usingResource[root]);
            _usingResource[i] = !this.Pooled && usingResource[root];
            _leakTracked[i] = !this.Pooled && !untracked[root] && !usingResource[root];
        }

        return this;
    }

    internal int GroupOf(ISymbol? symbol)
        => symbol is not null && _groupOf.TryGetValue(symbol, out int group) ? this.Find(group) : -1;

    internal void Untrack(ISymbol? symbol)
    {
        int group = this.GroupOf(symbol);
        if (group >= 0)
        {
            _untracked[group] = true;
            _leakTracked[group] = false;
        }
    }
}
