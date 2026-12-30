// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Describes the immutable metadata of a single column within a table schema.
/// </summary>
public sealed class ColumnSchema
{
    /// <summary>
    /// Gets the zero-based ordinal position of the column.
    /// </summary>
    public ushort Ordinal { get; }

    /// <summary>
    /// Gets the column name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the column data type.
    /// </summary>
    public ColumnDataType DataType { get; }

    /// <summary>
    /// Gets a value indicating whether this column is the table primary key.
    /// </summary>
    public bool IsKey { get; }

    /// <summary>
    /// Gets a value indicating whether this column auto-increments on insert.
    /// </summary>
    public bool IsAutoIncrement { get; }

    /// <summary>
    /// Gets a value indicating whether this column uses a nullable value type (<see cref="Nullable{T}"/>).
    /// </summary>
    public bool IsNullable { get; }

    /// <summary>
    /// Gets a value indicating whether this column holds variable-length data (<see cref="string"/> or <c>byte[]</c>).
    /// </summary>
    public bool IsVariableLength => this.DataType is ColumnDataType.String or ColumnDataType.Binary;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnSchema"/> class.
    /// </summary>
    /// <param name="ordinal">The zero-based column ordinal.</param>
    /// <param name="name">The column name.</param>
    /// <param name="dataType">The column data type.</param>
    /// <param name="isKey">Whether this column is the primary key.</param>
    /// <param name="isAutoIncrement">Whether this column auto-increments on insert.</param>
    /// <param name="isNullable">Whether this column uses a nullable value type.</param>
    public ColumnSchema(
        ushort ordinal,
        string name,
        ColumnDataType dataType,
        bool isKey = false,
        bool isAutoIncrement = false,
        bool isNullable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        this.Ordinal = ordinal;
        this.Name = name;
        this.DataType = dataType;
        this.IsKey = isKey;
        this.IsAutoIncrement = isAutoIncrement;
        this.IsNullable = isNullable;
    }
}
