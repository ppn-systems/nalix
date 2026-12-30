// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Extracts a strongly typed column value from a row struct by reference.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
/// <typeparam name="TColumn">The indexed column type.</typeparam>
/// <param name="row">The source row.</param>
/// <returns>The extracted column value.</returns>
public delegate TColumn ColumnValueSelector<TRow, out TColumn>(in TRow row)
    where TRow : struct;
