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
    /// Gets a value indicating whether this table is a transient event stream.
    /// </summary>
    public bool IsEphemeral { get; }

    /// <summary>
    /// Gets the deterministic 32-bit schema fingerprint computed from table and column metadata.
    /// </summary>
    public uint SchemaHash { get; }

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
    /// Gets the foreign key constraints declared on this table.
    /// </summary>
    public IReadOnlyList<ForeignKeySchema> ForeignKeys { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableSchema"/> class.
    /// </summary>
    /// <param name="id">The table identifier.</param>
    /// <param name="name">The canonical table name.</param>
    /// <param name="isEphemeral">Whether this table is a transient event stream.</param>
    public TableSchema(
        TableId id,
        string name,
        bool isEphemeral = false)
        : this(id, name, isEphemeral, keyColumnOrdinal: -1, columns: [], indexes: [])
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableSchema"/> class with full column and index metadata.
    /// </summary>
    /// <param name="id">The table identifier.</param>
    /// <param name="name">The canonical table name.</param>
    /// <param name="isEphemeral">Whether this table is a transient event stream.</param>
    /// <param name="keyColumnOrdinal">The zero-based ordinal of the primary key column, or <c>-1</c>.</param>
    /// <param name="columns">The ordered column definitions.</param>
    /// <param name="indexes">The secondary and unique index definitions.</param>
    public TableSchema(
        TableId id,
        string name,
        bool isEphemeral,
        int keyColumnOrdinal,
        IReadOnlyList<ColumnSchema> columns,
        IReadOnlyList<IndexSchema> indexes)
        : this(id, name, isEphemeral, keyColumnOrdinal, columns, indexes, foreignKeys: [])
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableSchema"/> class with full column, index, and foreign key metadata.
    /// </summary>
    /// <param name="id">The table identifier.</param>
    /// <param name="name">The canonical table name.</param>
    /// <param name="isEphemeral">Whether this table is a transient event stream.</param>
    /// <param name="keyColumnOrdinal">The zero-based ordinal of the primary key column, or <c>-1</c>.</param>
    /// <param name="columns">The ordered column definitions.</param>
    /// <param name="indexes">The secondary and unique index definitions.</param>
    /// <param name="foreignKeys">The foreign key definitions.</param>
    public TableSchema(
        TableId id,
        string name,
        bool isEphemeral,
        int keyColumnOrdinal,
        IReadOnlyList<ColumnSchema> columns,
        IReadOnlyList<IndexSchema> indexes,
        IReadOnlyList<ForeignKeySchema> foreignKeys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(indexes);
        ArgumentNullException.ThrowIfNull(foreignKeys);

        this.Id = id;
        this.Name = name;
        this.IsEphemeral = isEphemeral;
        this.KeyColumnOrdinal = keyColumnOrdinal;
        this.Columns = columns;
        this.Indexes = indexes;
        this.ForeignKeys = foreignKeys;
        this.SchemaHash = ComputeSchemaHash(name, isEphemeral, keyColumnOrdinal, columns);
    }

    private static uint ComputeSchemaHash(
        string name,
        bool isEphemeral,
        int keyColumnOrdinal,
        IReadOnlyList<ColumnSchema> columns)
    {
        uint hash = 2166136261U;
        hash = HashString(hash, name);
        hash = HashByte(hash, isEphemeral ? (byte)1 : (byte)0);
        hash = HashInt32(hash, keyColumnOrdinal);
        hash = HashInt32(hash, columns.Count);

        for (int i = 0; i < columns.Count; i++)
        {
            ColumnSchema col = columns[i];
            hash = HashInt32(hash, col.Ordinal);
            hash = HashString(hash, col.Name);
            hash = HashByte(hash, (byte)col.DataType);
            hash = HashByte(hash, col.IsKey ? (byte)1 : (byte)0);
            hash = HashByte(hash, col.IsAutoIncrement ? (byte)1 : (byte)0);
            if (col.IsNullable)
            {
                hash = HashByte(hash, 1);
            }
        }

        return hash;
    }

    private static uint HashString(uint hash, string text)
    {
        hash = HashInt32(hash, text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            hash ^= text[i];
            hash *= 16777619U;
        }

        return hash;
    }

    private static uint HashInt32(uint hash, int value)
    {
        unchecked
        {
            uint u = (uint)value;
            hash = HashByte(hash, (byte)u);
            hash = HashByte(hash, (byte)(u >> 8));
            hash = HashByte(hash, (byte)(u >> 16));
            hash = HashByte(hash, (byte)(u >> 24));
            return hash;
        }
    }

    private static uint HashByte(uint hash, byte value)
    {
        unchecked
        {
            hash ^= value;
            hash *= 16777619U;
            return hash;
        }
    }
}
