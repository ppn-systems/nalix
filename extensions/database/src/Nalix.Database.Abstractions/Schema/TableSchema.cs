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
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        this.Id = id;
        this.Name = name;
        this.IsPublic = isPublic;
        this.IsEphemeral = isEphemeral;
        this.CachePolicy = cachePolicy;
    }
}
