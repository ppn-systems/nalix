// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Marks a <c>partial struct</c> as a database table row schema.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class TableAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TableAttribute"/> class.
    /// </summary>
    public TableAttribute()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableAttribute"/> class with an explicit table name.
    /// </summary>
    /// <param name="name">The explicit table name.</param>
    public TableAttribute(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        this.Name = name;
    }

    /// <summary>
    /// Gets or sets the optional explicit table name. Defaults to the decorated struct name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this table is a transient event stream rather than persisted state.
    /// </summary>
    public bool IsEphemeral { get; set; }

    /// <summary>
    /// Gets or sets the memory eviction policy for this table's data pages (defaults to <see cref="TableEvictionPolicy.Pinned"/>).
    /// </summary>
    public TableEvictionPolicy EvictionPolicy { get; set; } = TableEvictionPolicy.Pinned;
}
