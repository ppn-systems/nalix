// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Queries;

/// <summary>
/// Evaluates a zero-allocation filter predicate against a row by reference.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <param name="row">The candidate row.</param>
/// <returns><see langword="true"/> if the row matches; otherwise, <see langword="false"/>.</returns>
public delegate bool RowPredicate<TRow>(in TRow row)
    where TRow : struct;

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

/// <summary>
/// Applies an in-place mutation to a row by reference during <c>ExecuteUpdate</c>.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <param name="row">The row to mutate.</param>
public delegate void RowMutator<TRow>(ref TRow row)
    where TRow : struct;

/// <summary>
/// Applies an in-place mutation to a row using caller-supplied state without closure allocation.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TState">The caller state type.</typeparam>
/// <param name="row">The row to mutate.</param>
/// <param name="state">The caller state.</param>
public delegate void StatefulRowMutator<TRow, TState>(ref TRow row, TState state)
    where TRow : struct;
