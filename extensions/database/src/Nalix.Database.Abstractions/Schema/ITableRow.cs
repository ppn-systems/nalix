// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Memory;

namespace Nalix.Database.Abstractions.Schema;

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
    /// Estimates the managed heap bytes owned by reference-typed columns of <paramref name="row"/>
    /// (UTF-16 <see cref="string"/> objects and byte arrays), excluding the row struct itself.
    /// </summary>
    /// <param name="row">The row value to measure.</param>
    /// <returns>The estimated heap bytes, used by tiered memory accounting.</returns>
    static abstract int GetHeapSize(in TSelf row);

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
