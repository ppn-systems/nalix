// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Describes a secondary or unique index on a table column.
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
    /// Gets the zero-based ordinal of the indexed column.
    /// </summary>
    public ushort ColumnOrdinal { get; }

    /// <summary>
    /// Gets a value indicating whether the index enforces uniqueness.
    /// </summary>
    public bool IsUnique { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexSchema"/> class.
    /// </summary>
    /// <param name="id">The stable index identifier.</param>
    /// <param name="name">The index name.</param>
    /// <param name="columnOrdinal">The zero-based ordinal of the indexed column.</param>
    /// <param name="isUnique">Whether the index enforces uniqueness.</param>
    public IndexSchema(IndexId id, string name, ushort columnOrdinal, bool isUnique)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        this.Id = id;
        this.Name = name;
        this.ColumnOrdinal = columnOrdinal;
        this.IsUnique = isUnique;
    }
}
