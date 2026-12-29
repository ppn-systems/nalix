// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Describes the immutable layout and constraints of a single column within a table schema.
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
    /// Gets the byte offset of this column within the fixed-length row slot.
    /// </summary>
    public int FixedOffset { get; }

    /// <summary>
    /// Gets the fixed byte width occupied in the row slot (scalars or <c>BlobHandle.ByteSize</c>).
    /// </summary>
    public int FixedSize { get; }

    /// <summary>
    /// Gets a value indicating whether this column is the table primary key.
    /// </summary>
    public bool IsKey { get; }

    /// <summary>
    /// Gets a value indicating whether this column auto-increments on insert.
    /// </summary>
    public bool IsAutoIncrement { get; }

    /// <summary>
    /// Gets a value indicating whether this column stores variable-length data in the blob arena.
    /// </summary>
    public bool IsVariableLength => this.DataType is ColumnDataType.String or ColumnDataType.Binary;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColumnSchema"/> class.
    /// </summary>
    /// <param name="ordinal">The zero-based column ordinal.</param>
    /// <param name="name">The column name.</param>
    /// <param name="dataType">The column data type.</param>
    /// <param name="fixedOffset">The byte offset within the fixed row slot.</param>
    /// <param name="fixedSize">The fixed byte width within the fixed row slot.</param>
    /// <param name="isKey">Whether this column is the primary key.</param>
    /// <param name="isAutoIncrement">Whether this column auto-increments on insert.</param>
    public ColumnSchema(
        ushort ordinal,
        string name,
        ColumnDataType dataType,
        int fixedOffset,
        int fixedSize,
        bool isKey = false,
        bool isAutoIncrement = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        this.Ordinal = ordinal;
        this.Name = name;
        this.DataType = dataType;
        this.FixedOffset = fixedOffset;
        this.FixedSize = fixedSize;
        this.IsKey = isKey;
        this.IsAutoIncrement = isAutoIncrement;
    }
}
