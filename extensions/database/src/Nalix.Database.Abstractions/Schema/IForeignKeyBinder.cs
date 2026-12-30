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

/// <summary>
/// Binds compile-time foreign key metadata to typed storage constraint evaluators without reflection.
/// </summary>
/// <typeparam name="TRow">The dependent row struct type.</typeparam>
public interface ITableForeignKeyMetadata<TRow>
    where TRow : struct
{
    /// <summary>
    /// Gets the immutable foreign key schema descriptor.
    /// </summary>
    ForeignKeySchema Schema { get; }

    /// <summary>
    /// Dispatches strongly typed principal key/row type arguments to <paramref name="binder"/>.
    /// </summary>
    /// <typeparam name="TResult">The bound evaluator result type.</typeparam>
    /// <param name="binder">The constraint binder.</param>
    /// <returns>The bound constraint evaluator.</returns>
    TResult Accept<TResult>(IForeignKeyBinder<TRow, TResult> binder);
}

/// <summary>
/// Receives compile-time typed principal key and principal row types from <see cref="ITableForeignKeyMetadata{TRow}"/>.
/// </summary>
/// <typeparam name="TRow">The dependent row struct type.</typeparam>
/// <typeparam name="TResult">The bound evaluator result type.</typeparam>
public interface IForeignKeyBinder<TRow, out TResult>
    where TRow : struct
{
    /// <summary>
    /// Creates a typed foreign key constraint evaluator for <typeparamref name="TPrincipalRow"/>.
    /// </summary>
    /// <typeparam name="TPrincipalKey">The principal table primary key type.</typeparam>
    /// <typeparam name="TPrincipalRow">The principal table row struct type.</typeparam>
    /// <param name="schema">The foreign key schema descriptor.</param>
    /// <param name="selector">Extracts the foreign key value from <typeparamref name="TRow"/>.</param>
    /// <param name="resetter">Resets the foreign key column on <typeparamref name="TRow"/> to <c>default</c>.</param>
    /// <param name="dependentIndexOrdinal">The secondary index ordinal on the dependent column, or <c>-1</c>.</param>
    /// <returns>The bound constraint evaluator.</returns>
    TResult Bind<TPrincipalKey, TPrincipalRow>(
        ForeignKeySchema schema,
        ColumnValueSelector<TRow, TPrincipalKey> selector,
        ColumnValueResetter<TRow> resetter,
        int dependentIndexOrdinal)
        where TPrincipalKey : notnull, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
        where TPrincipalRow : struct, IKeyedTableRow<TPrincipalRow, TPrincipalKey>;

    /// <summary>
    /// Creates a typed foreign key constraint evaluator for a nullable value-type foreign key column referencing <typeparamref name="TPrincipalRow"/>.
    /// </summary>
    /// <typeparam name="TPrincipalKey">The principal table primary key value type.</typeparam>
    /// <typeparam name="TPrincipalRow">The principal table row struct type.</typeparam>
    /// <param name="schema">The foreign key schema descriptor.</param>
    /// <param name="selector">Extracts the nullable foreign key value from <typeparamref name="TRow"/>.</param>
    /// <param name="resetter">Resets the foreign key column on <typeparamref name="TRow"/> to <c>null</c>.</param>
    /// <param name="dependentIndexOrdinal">The secondary index ordinal on the dependent column, or <c>-1</c>.</param>
    /// <returns>The bound constraint evaluator.</returns>
    TResult BindNullable<TPrincipalKey, TPrincipalRow>(
        ForeignKeySchema schema,
        ColumnValueSelector<TRow, TPrincipalKey?> selector,
        ColumnValueResetter<TRow> resetter,
        int dependentIndexOrdinal)
        where TPrincipalKey : struct, IEquatable<TPrincipalKey>, IComparable<TPrincipalKey>
        where TPrincipalRow : struct, IKeyedTableRow<TPrincipalRow, TPrincipalKey>;
}
