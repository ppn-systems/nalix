// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Receives compile-time <c>TKey</c> and <c>TRow</c> type arguments from <see cref="ITableRow{TSelf}"/>
/// without reflection for Native AOT table registration and typed operations.
/// </summary>
/// <typeparam name="TResult">The bound result type.</typeparam>
public interface ITableRowBinder<out TResult>
{
    /// <summary>
    /// Executes an operation with the row's primary key type <typeparamref name="TKey"/> and row type <typeparamref name="TRow"/>.
    /// </summary>
    /// <typeparam name="TKey">The primary key type.</typeparam>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <returns>The bound result.</returns>
    TResult Bind<TKey, TRow>()
        where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
        where TRow : struct, IKeyedTableRow<TRow, TKey>;
}
