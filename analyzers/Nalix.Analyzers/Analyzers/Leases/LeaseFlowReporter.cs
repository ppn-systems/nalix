// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Leases;

/// <summary>
/// Reports what the lease flow analysis finds: nothing while the states are still being computed, and each finding once
/// although a block can be walked in several contexts.
/// </summary>
internal sealed class LeaseFlowReporter
{
    private readonly OperationBlockAnalysisContext _context;
    private readonly HashSet<long> _reported = [];

    internal LeaseFlowReporter(OperationBlockAnalysisContext context) => _context = context;

    /// <summary>True once the states are final.</summary>
    internal bool Enabled { get; set; }

    internal void ReportLeak(ISymbol symbol)
    {
        if (symbol.Locations.Length > 0 && _reported.Add(((long)symbol.Locations[0].SourceSpan.Start << 3) | 7))
        {
            _context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.PotentialBufferLeaseLeak,
                symbol.Locations[0],
                symbol.Name));
        }
    }

    internal void ReportPooled(IOperation anchor, string name, string action, byte current)
    {
        if (this.Enabled && _reported.Add(((long)anchor.Syntax.SpanStart << 3) | 5))
        {
            _context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.PooledObjectUsedAfterReturn,
                anchor.Syntax.GetLocation(),
                name,
                action,
                (current & (LeaseStates.Owned | LeaseStates.Null)) != 0 ? " on another path" : string.Empty));
        }
    }

    internal void Report(DiagnosticDescriptor descriptor, IOperation anchor, string name, string? description)
    {
        if (!this.Enabled)
        {
            return;
        }

        long rule = descriptor.Id switch
        {
            "NALIX108" => 1,
            "NALIX109" => 2,
            "NALIX110" => 3,
            _ => 4
        };

        if (!_reported.Add(((long)anchor.Syntax.SpanStart << 3) | rule))
        {
            return;
        }

        _context.ReportDiagnostic(description is null
            ? Diagnostic.Create(descriptor, anchor.Syntax.GetLocation(), name)
            : Diagnostic.Create(descriptor, anchor.Syntax.GetLocation(), name, description));
    }
}
