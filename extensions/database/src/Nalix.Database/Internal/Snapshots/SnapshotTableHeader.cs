// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// What a snapshot says about a table in front of its rows.
/// </summary>
internal readonly struct SnapshotTableHeader
{
    public readonly TableId TableId;
    public readonly uint SchemaHash;
    public readonly ulong NextAutoIncrementValue;
    public readonly int RowCount;

    /// <summary>The columns with which the rows were written.</summary>
    public readonly ColumnSchema[] Columns;

    public SnapshotTableHeader(SnapshotChunkReader reader, string fileName)
    {
        TableId = new TableId(reader.ReadUInt32());
        SchemaHash = reader.ReadUInt32();
        NextAutoIncrementValue = reader.ReadUInt64();
        RowCount = reader.ReadInt32();
        int columnCount = reader.ReadInt32();
        if (RowCount < 0 || columnCount <= 0)
        {
            throw new DatabaseCorruptionException($"Snapshot '{fileName}' contains invalid table metadata counts.");
        }

        Columns = new ColumnSchema[columnCount];
        for (int i = 0; i < columnCount; i++)
        {
            ushort ordinal = reader.ReadUInt16();
            ColumnDataType type = (ColumnDataType)reader.ReadByte();
            bool isKey = reader.ReadByte() != 0;
            byte flags = reader.ReadByte();
            Columns[i] = new ColumnSchema(ordinal, reader.ReadString(), type, isKey, (flags & 1) != 0, (flags & 2) != 0);
        }
    }
}
