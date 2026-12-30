// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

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
