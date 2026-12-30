// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Memory;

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

/// <summary>
/// Defines the compile-time contract implemented by source-generated table row structs.
/// </summary>
/// <typeparam name="TSelf">The concrete row struct type.</typeparam>
public interface ITableRow<TSelf>
    where TSelf : struct, ITableRow<TSelf>
{
    /// <summary>
    /// Gets the immutable schema metadata for <typeparamref name="TSelf"/>.
    /// </summary>
    static abstract TableSchema Schema { get; }

    /// <summary>
    /// Gets the canonical table name for <typeparamref name="TSelf"/>.
    /// </summary>
    static abstract string TableName { get; }

    /// <summary>
    /// Creates the secondary and unique index instances declared on <typeparamref name="TSelf"/>.
    /// </summary>
    /// <returns>An array of zero-boxing typed indexes for this table.</returns>
    static abstract ITableIndex<TSelf>[] CreateIndexes();

    /// <summary>
    /// Creates the foreign key constraint metadata descriptors declared on <typeparamref name="TSelf"/>.
    /// </summary>
    /// <returns>An array of foreign key metadata descriptors.</returns>
    static abstract ITableForeignKeyMetadata<TSelf>[] CreateForeignKeys();

    /// <summary>
    /// Computes the exact binary byte count required to serialize <paramref name="row"/>.
    /// </summary>
    /// <param name="row">The row value to measure.</param>
    /// <returns>The exact number of bytes written by <see cref="Write"/>.</returns>
    static abstract int GetSerializedSize(in TSelf row);

    /// <summary>
    /// Serializes <paramref name="row"/> into <paramref name="writer"/>.
    /// </summary>
    /// <param name="writer">The destination binary writer.</param>
    /// <param name="row">The row value to serialize.</param>
    static abstract void Write(ref DataWriter writer, in TSelf row);

    /// <summary>
    /// Deserializes a <typeparamref name="TSelf"/> instance from <paramref name="reader"/>.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <returns>The deserialized row struct.</returns>
    static abstract TSelf Read(ref DataReader reader);

    /// <summary>
    /// Deserializes a <typeparamref name="TSelf"/> instance from an older or evolved <paramref name="sourceColumns"/> layout,
    /// applying <c>[ColumnDefault]</c> values for newly added columns and skipping removed columns.
    /// </summary>
    /// <param name="reader">The source binary reader.</param>
    /// <param name="sourceColumns">The column schema of the persisted payload.</param>
    /// <returns>The migrated row struct.</returns>
    static abstract TSelf ReadCompatible(ref DataReader reader, ReadOnlySpan<ColumnSchema> sourceColumns);

    /// <summary>
    /// Dispatches the compile-time <c>TKey</c> and <typeparamref name="TSelf"/> types to <paramref name="binder"/>.
    /// </summary>
    /// <typeparam name="TResult">The bound result type.</typeparam>
    /// <param name="binder">The row binder.</param>
    /// <returns>The bound result.</returns>
    static abstract TResult AcceptRowBinder<TResult>(ITableRowBinder<TResult> binder);

    /// <summary>
    /// Adds any non-empty <see cref="BlobId"/> values referenced by <paramref name="row"/> into <paramref name="liveBlobs"/>.
    /// </summary>
    /// <param name="row">The row instance to inspect.</param>
    /// <param name="liveBlobs">The destination set of live referenced blob identifiers.</param>
    static abstract void CollectReferencedBlobs(in TSelf row, HashSet<BlobId> liveBlobs);
}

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
}
