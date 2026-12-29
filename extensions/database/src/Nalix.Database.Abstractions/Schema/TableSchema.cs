// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Describes the immutable metadata of a registered database table.
/// </summary>
public sealed class TableSchema
{
    /// <summary>
    /// Gets the stable table identifier.
    /// </summary>
    public TableId Id { get; }

    /// <summary>
    /// Gets the canonical table name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets a value indicating whether clients may replicate this table directly.
    /// </summary>
    public bool IsPublic { get; }

    /// <summary>
    /// Gets a value indicating whether this table is a transient event stream.
    /// </summary>
    public bool IsEphemeral { get; }

    /// <summary>
    /// Gets the storage residency policy for this table.
    /// </summary>
    public TableCachePolicy CachePolicy { get; }

    /// <summary>
    /// Gets the fixed slot size in bytes for rows stored in a page.
    /// </summary>
    public int FixedRowSize { get; }

    /// <summary>
    /// Gets the zero-based ordinal of the primary key column, or <c>-1</c> if unspecified.
    /// </summary>
    public int KeyColumnOrdinal { get; }

    /// <summary>
    /// Gets the ordered column definitions of the table.
    /// </summary>
    public IReadOnlyList<ColumnSchema> Columns { get; }

    /// <summary>
    /// Gets the secondary and unique index definitions of the table.
    /// </summary>
    public IReadOnlyList<IndexSchema> Indexes { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableSchema"/> class.
    /// </summary>
    /// <param name="id">The table identifier.</param>
    /// <param name="name">The canonical table name.</param>
    /// <param name="isPublic">Whether clients may replicate this table directly.</param>
    /// <param name="isEphemeral">Whether this table is a transient event stream.</param>
    /// <param name="cachePolicy">The storage residency policy.</param>
    public TableSchema(
        TableId id,
        string name,
        bool isPublic = false,
        bool isEphemeral = false,
        TableCachePolicy cachePolicy = TableCachePolicy.InMemory)
        : this(id, name, isPublic, isEphemeral, cachePolicy, fixedRowSize: 0, keyColumnOrdinal: -1, columns: [], indexes: [])
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableSchema"/> class with full column and index metadata.
    /// </summary>
    /// <param name="id">The table identifier.</param>
    /// <param name="name">The canonical table name.</param>
    /// <param name="isPublic">Whether clients may replicate this table directly.</param>
    /// <param name="isEphemeral">Whether this table is a transient event stream.</param>
    /// <param name="cachePolicy">The storage residency policy.</param>
    /// <param name="fixedRowSize">The fixed slot size in bytes for rows stored in a page.</param>
    /// <param name="keyColumnOrdinal">The zero-based ordinal of the primary key column, or <c>-1</c>.</param>
    /// <param name="columns">The ordered column definitions.</param>
    /// <param name="indexes">The secondary and unique index definitions.</param>
    public TableSchema(
        TableId id,
        string name,
        bool isPublic,
        bool isEphemeral,
        TableCachePolicy cachePolicy,
        int fixedRowSize,
        int keyColumnOrdinal,
        IReadOnlyList<ColumnSchema> columns,
        IReadOnlyList<IndexSchema> indexes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(indexes);

        this.Id = id;
        this.Name = name;
        this.IsPublic = isPublic;
        this.IsEphemeral = isEphemeral;
        this.CachePolicy = cachePolicy;
        this.FixedRowSize = fixedRowSize;
        this.KeyColumnOrdinal = keyColumnOrdinal;
        this.Columns = columns;
        this.Indexes = indexes;
    }
}
