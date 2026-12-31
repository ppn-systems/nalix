// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.InteropServices;
using System.Text;
using Nalix.Codec.Extensions;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Tables;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Wal;

internal static class WalSchemaDirectoryCodec
{
    private const uint SchemaVersionTrailerMagic = 0x52455653U; // "SVER"
    private const uint SchemaContinuityTrailerMagic = 0x32525653U; // "SVR2"

    public static byte[] BuildPayload(
        IReadOnlyList<ITableStorage> orderedTables,
        int schemaVersion = 0,
        ulong prevSegmentMaxLsn = 0UL)
    {
        int persistentCount = 0;
        bool includeTrailer = schemaVersion > 0 || prevSegmentMaxLsn > 0UL;
        int totalBytes = sizeof(int) + (includeTrailer ? sizeof(uint) + sizeof(int) + sizeof(ulong) : 0);
        for (int i = 0; i < orderedTables.Count; i++)
        {
            TableSchema schema = orderedTables[i].Schema;
            if (schema.IsEphemeral)
            {
                continue;
            }

            persistentCount++;
            totalBytes += sizeof(uint) + sizeof(uint) + sizeof(int);
            IReadOnlyList<ColumnSchema> cols = schema.Columns;
            for (int c = 0; c < cols.Count; c++)
            {
                totalBytes += sizeof(ushort) + 3 + sizeof(int) + Encoding.UTF8.GetByteCount(cols[c].Name);
            }
        }

        byte[] buffer = new byte[totalBytes];
        DataWriter writer = new(buffer);
        try
        {
            writer.Write(persistentCount);

            for (int i = 0; i < orderedTables.Count; i++)
            {
                TableSchema schema = orderedTables[i].Schema;
                if (schema.IsEphemeral)
                {
                    continue;
                }

                IReadOnlyList<ColumnSchema> cols = schema.Columns;
                writer.Write(schema.Id.Value);
                writer.Write(schema.SchemaHash);
                writer.Write(cols.Count);

                for (int c = 0; c < cols.Count; c++)
                {
                    ColumnSchema col = cols[c];
                    writer.Write(col.Ordinal);
                    writer.Write((byte)col.DataType);
                    writer.Write(col.IsKey ? (byte)1 : (byte)0);
                    writer.Write((byte)((col.IsAutoIncrement ? 1 : 0) | (col.IsNullable ? 2 : 0)));

                    int nameBytes = Encoding.UTF8.GetByteCount(col.Name);
                    writer.Write(nameBytes);
                    if (nameBytes > 0)
                    {
                        writer.Expand(nameBytes);
                        _ = Encoding.UTF8.GetBytes(col.Name.AsSpan(), writer.FreeBuffer[..nameBytes]);
                        writer.Advance(nameBytes);
                    }
                }
            }

            if (schemaVersion > 0 || prevSegmentMaxLsn > 0UL)
            {
                writer.Write(SchemaContinuityTrailerMagic);
                writer.Write(schemaVersion);
                writer.Write(prevSegmentMaxLsn);
            }
        }
        finally
        {
            writer.Dispose();
        }

        return buffer;
    }

    public static Dictionary<TableId, WalTableSchemaEntry> Parse(
        ReadOnlySpan<byte> payload,
        string fileName,
        out int schemaVersion,
        out ulong prevSegmentMaxLsn)
    {
        schemaVersion = 0;
        prevSegmentMaxLsn = 0UL;
        DataReader reader = new(payload);
        try
        {
            int tableCount = reader.ReadInt32();
            if (reader.IsFailed || tableCount < 0)
            {
                throw new DatabaseCorruptionException($"WAL segment '{fileName}' has an invalid schema table count.");
            }

            Dictionary<TableId, WalTableSchemaEntry> map = new(tableCount);
            for (int t = 0; t < tableCount; t++)
            {
                TableId tableId = new(reader.ReadUInt32());
                uint schemaHash = reader.ReadUInt32();
                int colCount = reader.ReadInt32();
                if (reader.IsFailed || colCount < 0)
                {
                    throw new DatabaseCorruptionException($"WAL segment '{fileName}' has invalid table schema metadata.");
                }

                ColumnSchema[] cols = new ColumnSchema[colCount];
                for (int c = 0; c < colCount; c++)
                {
                    ushort ordinal = reader.ReadUInt16();
                    ColumnDataType dataType = (ColumnDataType)reader.ReadByte();
                    bool isKey = reader.ReadByte() != 0;
                    byte flags = reader.ReadByte();
                    bool isAutoInc = (flags & 1) != 0;
                    bool isNullable = (flags & 2) != 0;
                    int nameLen = reader.ReadInt32();
                    if (reader.IsFailed || nameLen < 0 || nameLen > reader.BytesRemaining)
                    {
                        throw new DatabaseCorruptionException($"WAL segment '{fileName}' has invalid column name length.");
                    }

                    string colName;
                    if (nameLen == 0)
                    {
                        colName = string.Empty;
                    }
                    else
                    {
                        colName = Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpan(ref reader.GetSpanReference(nameLen), nameLen));
                        reader.Advance(nameLen);
                    }

                    cols[c] = new ColumnSchema(ordinal, colName, dataType, isKey, isAutoInc, isNullable);
                }

                map[tableId] = new WalTableSchemaEntry(schemaHash, cols);
            }

            if (reader.BytesRemaining == sizeof(uint) + sizeof(int) + sizeof(ulong))
            {
                uint magic = reader.ReadUInt32();
                int version = reader.ReadInt32();
                ulong prevMax = reader.ReadUInt64();
                if (reader.IsFailed || magic != SchemaContinuityTrailerMagic || version < 0)
                {
                    throw new DatabaseCorruptionException($"WAL segment '{fileName}' schema directory contains an invalid continuity trailer.");
                }

                schemaVersion = version;
                prevSegmentMaxLsn = prevMax;
            }
            else if (reader.BytesRemaining == sizeof(uint) + sizeof(int))
            {
                uint magic = reader.ReadUInt32();
                int version = reader.ReadInt32();
                if (reader.IsFailed || magic != SchemaVersionTrailerMagic || version < 0)
                {
                    throw new DatabaseCorruptionException($"WAL segment '{fileName}' schema directory contains an invalid version trailer.");
                }

                schemaVersion = version;
            }
            else if (reader.IsFailed || reader.BytesRemaining != 0)
            {
                throw new DatabaseCorruptionException($"WAL segment '{fileName}' schema directory contains trailing or truncated bytes.");
            }

            return map;
        }
        finally
        {
            reader.Dispose();
        }
    }
}
