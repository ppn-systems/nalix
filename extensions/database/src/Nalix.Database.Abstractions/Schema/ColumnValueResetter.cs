// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Resets a column value on a row struct to <c>default</c> during a <c>SetDefault</c> referential action.
/// </summary>
/// <typeparam name="TRow">The dependent row struct type.</typeparam>
/// <param name="row">The row to mutate.</param>
public delegate void ColumnValueResetter<TRow>(ref TRow row)
    where TRow : struct;
