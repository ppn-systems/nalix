// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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
    /// Gets the fixed slot size in bytes occupied by <typeparamref name="TSelf"/> inside a storage page.
    /// </summary>
    static abstract int FixedRowSize { get; }

    /// <summary>
    /// Writes the fixed-length representation of <paramref name="row"/> into <paramref name="destination"/>,
    /// offloading variable-length fields through <paramref name="blobWriter"/>.
    /// </summary>
    /// <param name="row">The row value to encode.</param>
    /// <param name="destination">The target fixed-slot span.</param>
    /// <param name="blobWriter">The blob writer used for variable-length fields.</param>
    static abstract void WriteFixed(in TSelf row, Span<byte> destination, IRowBlobWriter blobWriter);

    /// <summary>
    /// Reads a row from its fixed-length slot representation in <paramref name="source"/>.
    /// </summary>
    /// <param name="source">The source fixed-slot span.</param>
    /// <param name="blobReader">The blob reader used for variable-length fields.</param>
    /// <returns>The reconstructed row struct.</returns>
    static abstract TSelf ReadFixed(ReadOnlySpan<byte> source, IRowBlobReader blobReader);

    /// <summary>
    /// Computes the exact inline wire byte count for <paramref name="row"/>.
    /// </summary>
    /// <param name="row">The row value to measure.</param>
    /// <returns>The number of bytes required by <see cref="SerializeWire"/>.</returns>
    static abstract int GetWireByteCount(in TSelf row);

    /// <summary>
    /// Serializes <paramref name="row"/> into its self-contained inline wire representation.
    /// </summary>
    /// <param name="row">The row value to serialize.</param>
    /// <param name="destination">The destination span.</param>
    /// <returns>The total number of bytes written.</returns>
    static abstract int SerializeWire(in TSelf row, Span<byte> destination);

    /// <summary>
    /// Deserializes a row from its self-contained inline wire representation.
    /// </summary>
    /// <param name="source">The source wire span.</param>
    /// <param name="bytesRead">Receives the number of bytes consumed from <paramref name="source"/>.</param>
    /// <returns>The deserialized row struct.</returns>
    static abstract TSelf DeserializeWire(ReadOnlySpan<byte> source, out int bytesRead);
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
