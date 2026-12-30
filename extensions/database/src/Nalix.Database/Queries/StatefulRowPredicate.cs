// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Queries;

/// <summary>
/// Evaluates a zero-allocation filter predicate using caller-supplied state without closure allocation.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TState">The caller state type.</typeparam>
/// <param name="row">The candidate row.</param>
/// <param name="state">The caller state.</param>
/// <returns><see langword="true"/> if the row matches; otherwise, <see langword="false"/>.</returns>
public delegate bool StatefulRowPredicate<TRow, in TState>(in TRow row, TState state)
    where TRow : struct;
