// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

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

/// <summary>
/// Defines non-boxing maintenance hooks for a secondary or unique index on <typeparamref name="TRow"/>.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
public interface ITableIndex<TRow>
    where TRow : struct
{
    /// <summary>
    /// Gets the immutable metadata describing this index.
    /// </summary>
    IndexSchema Schema { get; }

    /// <summary>
    /// Validates that inserting <paramref name="row"/> does not violate uniqueness constraints.
    /// </summary>
    /// <param name="row">The candidate row.</param>
    void ValidateInsert(in TRow row);

    /// <summary>
    /// Validates that updating <paramref name="oldRow"/> to <paramref name="newRow"/> does not violate uniqueness constraints.
    /// </summary>
    /// <param name="oldRow">The existing row.</param>
    /// <param name="newRow">The updated row.</param>
    void ValidateUpdate(in TRow oldRow, in TRow newRow);

    /// <summary>
    /// Inserts <paramref name="address"/> into the index for <paramref name="row"/>.
    /// </summary>
    /// <param name="address">The physical row address.</param>
    /// <param name="row">The inserted row.</param>
    void Insert(RowAddress address, in TRow row);

    /// <summary>
    /// Updates the index entry for <paramref name="address"/> from <paramref name="oldRow"/> to <paramref name="newRow"/>.
    /// </summary>
    /// <param name="address">The physical row address.</param>
    /// <param name="oldRow">The prior row value.</param>
    /// <param name="newRow">The new row value.</param>
    void Update(RowAddress address, in TRow oldRow, in TRow newRow);

    /// <summary>
    /// Removes <paramref name="address"/> from the index for <paramref name="row"/>.
    /// </summary>
    /// <param name="address">The physical row address.</param>
    /// <param name="row">The removed row.</param>
    void Remove(RowAddress address, in TRow row);

    /// <summary>
    /// Clears all entries in this index.
    /// </summary>
    void Clear();
}
