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
