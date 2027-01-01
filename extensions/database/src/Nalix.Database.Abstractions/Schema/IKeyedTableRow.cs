// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Extends <see cref="ITableRow{TSelf}"/> with strongly typed primary key accessors.
/// </summary>
/// <typeparam name="TSelf">The concrete row struct type.</typeparam>
/// <typeparam name="TKey">The primary key type.</typeparam>
public interface IKeyedTableRow<TSelf, TKey> : ITableRow<TSelf>
    where TSelf : struct, IKeyedTableRow<TSelf, TKey>
    where TKey : notnull, IEquatable<TKey>, IComparable<TKey>
{
    /// <summary>
    /// Extracts the primary key from <paramref name="row"/>.
    /// </summary>
    /// <param name="row">The source row.</param>
    /// <returns>The primary key value.</returns>
    static abstract TKey GetKey(in TSelf row);

    /// <summary>
    /// Assigns the primary key on <paramref name="row"/>.
    /// </summary>
    /// <param name="row">The target row.</param>
    /// <param name="key">The primary key value to assign.</param>
    static abstract void SetKey(ref TSelf row, TKey key);

    /// <summary>
    /// Gets the compile-time generated binary codec for <typeparamref name="TKey"/>.
    /// </summary>
    static abstract KeyCodec<TKey> PrimaryKeyCodec { get; }
}
