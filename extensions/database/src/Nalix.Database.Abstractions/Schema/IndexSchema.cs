// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Describes a secondary, unique, composite, or ordered index on a table.
/// </summary>
public sealed class IndexSchema
{
    /// <summary>
    /// Gets the stable index identifier.
    /// </summary>
    public IndexId Id { get; }

    /// <summary>
    /// Gets the index name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the zero-based ordinal of the leading indexed column.
    /// </summary>
    public ushort ColumnOrdinal { get; }

    /// <summary>
    /// Gets the ordered zero-based column ordinals covered by this index.
    /// </summary>
    public IReadOnlyList<ushort> ColumnOrdinals { get; }

    /// <summary>
    /// Gets a value indicating whether the index enforces uniqueness.
    /// </summary>
    public bool IsUnique { get; }

    /// <summary>
    /// Gets a value indicating whether the index maintains sorted key order for range queries.
    /// </summary>
    public bool IsOrdered { get; }

    /// <summary>
    /// Gets a value indicating whether this index spans multiple columns.
    /// </summary>
    public bool IsComposite => this.ColumnOrdinals.Count > 1;

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexSchema"/> class for a single-column hash index.
    /// </summary>
    /// <param name="id">The stable index identifier.</param>
    /// <param name="name">The index name.</param>
    /// <param name="columnOrdinal">The zero-based ordinal of the indexed column.</param>
    /// <param name="isUnique">Whether the index enforces uniqueness.</param>
    public IndexSchema(IndexId id, string name, ushort columnOrdinal, bool isUnique)
        : this(id, name, [columnOrdinal], isUnique, isOrdered: false)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexSchema"/> class.
    /// </summary>
    /// <param name="id">The stable index identifier.</param>
    /// <param name="name">The index name.</param>
    /// <param name="columnOrdinals">The ordered zero-based column ordinals covered by this index.</param>
    /// <param name="isUnique">Whether the index enforces uniqueness.</param>
    /// <param name="isOrdered">Whether the index maintains sorted order for range queries.</param>
    public IndexSchema(
        IndexId id,
        string name,
        IReadOnlyList<ushort> columnOrdinals,
        bool isUnique,
        bool isOrdered = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columnOrdinals);
        if (columnOrdinals.Count == 0)
        {
            throw new ArgumentException("IndexSchema requires at least one column ordinal.", nameof(columnOrdinals));
        }

        this.Id = id;
        this.Name = name;
        this.ColumnOrdinal = columnOrdinals[0];
        this.ColumnOrdinals = columnOrdinals;
        this.IsUnique = isUnique;
        this.IsOrdered = isOrdered;
    }
}
