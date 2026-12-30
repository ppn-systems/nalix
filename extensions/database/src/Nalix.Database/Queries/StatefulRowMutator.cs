// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Queries;

/// <summary>
/// Applies an in-place mutation to a row using caller-supplied state without closure allocation.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <typeparam name="TState">The caller state type.</typeparam>
/// <param name="row">The row to mutate.</param>
/// <param name="state">The caller state.</param>
public delegate void StatefulRowMutator<TRow, TState>(ref TRow row, TState state)
    where TRow : struct;
