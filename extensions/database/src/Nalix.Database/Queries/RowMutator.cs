// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Queries;

/// <summary>
/// Applies an in-place mutation to a row by reference during <c>ExecuteUpdate</c>.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
/// <param name="row">The row to mutate.</param>
public delegate void RowMutator<TRow>(ref TRow row)
    where TRow : struct;
