// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// Writes and restores point-in-time checksummed, LZ4-compressed database snapshots using 64 KiB streaming chunks,
/// schema evolution, fallback recovery, and snapshot retention pruning.
/// </summary>
internal sealed class SnapshotStore
{
    private readonly IStorageDevice _device;

    public SnapshotStore(IStorageDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
    }

    public void WriteSnapshotToTempFile(
        LogSequenceNumber lsn,
        IReadOnlyCollection<ITableStorage> tables,
        bool compress,
        out string tempName,
        out string finalName,
        int schemaVersion = 0)
    {
        ArgumentNullException.ThrowIfNull(tables);

        int persistentCount = 0;
        foreach (ITableStorage table in tables)
        {
            if (!table.Schema.IsEphemeral)
            {
                persistentCount++;
            }
        }

        tempName = string.Format(CultureInfo.InvariantCulture, "snap_{0:D20}.tmp", lsn.Value);
        finalName = string.Format(CultureInfo.InvariantCulture, "snap_{0:D20}.dat", lsn.Value);

        try
        {
            using IStorageFile file = _device.OpenFile(tempName, writable: true, truncate: true);
            using SnapshotChunkWriter writer = new(file, lsn, persistentCount, compress, schemaVersion);

            foreach (ITableStorage table in tables)
            {
                if (table.Schema.IsEphemeral)
                {
                    continue;
                }

                table.WriteSnapshotStream(writer);
            }

            writer.Finish();
        }
        catch
        {
            _device.DeleteFile(tempName);
            throw;
        }
    }

    public LogSequenceNumber CommitTempSnapshot(string tempName, string finalName, int retainedSnapshotCount)
    {
        _device.MoveFile(tempName, finalName, overwrite: true);
        return this.PruneSnapshots(retainedSnapshotCount);
    }

    public LogSequenceNumber PruneSnapshots(int retainedCount)
    {
        List<(ulong Lsn, string FileName)> candidates = this.DiscoverSnapshots(deleteTemps: false);
        if (candidates.Count == 0)
        {
            return LogSequenceNumber.Zero;
        }

        int keepCount = retainedCount < 1 ? candidates.Count : Math.Min(retainedCount, candidates.Count);
        for (int i = keepCount; i < candidates.Count; i++)
        {
            _device.DeleteFile(candidates[i].FileName);
        }

        return new LogSequenceNumber(candidates[keepCount - 1].Lsn);
    }

    public bool TryLoadLatestValidSnapshot(
        Dictionary<TableId, ITableStorage> tables,
        LogSequenceNumber minFallbackWalBaseLsn,
        bool allowAutomaticSchemaUpgrade,
        out LogSequenceNumber snapshotLsn)
        => this.TryLoadLatestValidSnapshot(
            tables,
            minFallbackWalBaseLsn,
            allowAutomaticSchemaUpgrade,
            currentSchemaVersion: 0,
            out snapshotLsn);

    public bool TryLoadLatestValidSnapshot(
        Dictionary<TableId, ITableStorage> tables,
        LogSequenceNumber minFallbackWalBaseLsn,
        bool allowAutomaticSchemaUpgrade,
        int currentSchemaVersion,
        out LogSequenceNumber snapshotLsn)
    {
        ArgumentNullException.ThrowIfNull(tables);

        List<(ulong Lsn, string FileName)> candidates = this.DiscoverSnapshots(deleteTemps: true);
        if (candidates.Count == 0)
        {
            snapshotLsn = LogSequenceNumber.Zero;
            return false;
        }

        DatabaseException? primaryFailure = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            (ulong candidateLsn, string fileName) = candidates[i];
            if (i > 0)
            {
                bool walCoversCandidate = minFallbackWalBaseLsn.Value > 0UL &&
                                          minFallbackWalBaseLsn.Value <= candidateLsn + 1UL;
                if (!walCoversCandidate)
                {
                    throw primaryFailure!;
                }
            }

            try
            {
                snapshotLsn = this.LoadSingleSnapshot(fileName, tables, allowAutomaticSchemaUpgrade, currentSchemaVersion);
                return true;
            }
            catch (DatabaseCorruptionException ex) when (i < candidates.Count - 1)
            {
                primaryFailure ??= ex;
            }
            catch (DatabaseEncryptionException ex)
                when (i < candidates.Count - 1 &&
                      ex.ErrorCode is DatabaseEncryptionErrorCode.AuthenticationFailed or DatabaseEncryptionErrorCode.CorruptedFileHeader)
            {
                primaryFailure ??= ex;
            }
        }

        throw primaryFailure ?? new DatabaseCorruptionException("Failed to load any valid snapshot.");
    }

    private LogSequenceNumber LoadSingleSnapshot(
        string fileName,
        Dictionary<TableId, ITableStorage> tables,
        bool allowAutomaticSchemaUpgrade,
        int currentSchemaVersion)
    {
        foreach (ITableStorage table in tables.Values)
        {
            table.ClearAll();
        }

        try
        {
            using IStorageFile file = _device.OpenFile(fileName, writable: false);
            using SnapshotChunkReader reader = new(file, fileName);

            if (reader.SchemaVersion > currentSchemaVersion)
            {
                throw new DatabaseSchemaMismatchException(
                    $"Snapshot '{fileName}' was written by schema version {reader.SchemaVersion}, which is newer than the current application schema version {currentSchemaVersion}.");
            }

            for (int t = 0; t < reader.PersistentTableCount; t++)
            {
                TableId tableId = new(reader.ReadUInt32());
                uint schemaHash = reader.ReadUInt32();
                ulong nextAutoInc = reader.ReadUInt64();
                int rowCount = reader.ReadInt32();
                int columnCount = reader.ReadInt32();

                if (rowCount < 0 || columnCount < 0)
                {
                    throw new DatabaseCorruptionException($"Snapshot '{fileName}' contains negative table metadata counts.");
                }

                ColumnSchema[] savedColumns = new ColumnSchema[columnCount];
                for (int c = 0; c < columnCount; c++)
                {
                    ushort colOrdinal = reader.ReadUInt16();
                    ColumnDataType colType = (ColumnDataType)reader.ReadByte();
                    bool isKey = reader.ReadByte() != 0;
                    byte flags = reader.ReadByte();
                    bool isAutoInc = (flags & 1) != 0;
                    bool isNullable = (flags & 2) != 0;
                    string colName = reader.ReadString();
                    savedColumns[c] = new ColumnSchema(colOrdinal, colName, colType, isKey, isAutoInc, isNullable);
                }

                if (tables.TryGetValue(tableId, out ITableStorage? container))
                {
                    if (container.Schema.SchemaHash == schemaHash)
                    {
                        container.ReadSnapshotStream(reader, rowCount, nextAutoInc);
                    }
                    else if (allowAutomaticSchemaUpgrade)
                    {
                        container.ReadSnapshotStreamCompatible(reader, rowCount, nextAutoInc, savedColumns);
                    }
                    else
                    {
                        throw new DatabaseSchemaMismatchException(
                            $"Snapshot '{fileName}' schema mismatch for table '{container.Schema.Name}' " +
                            $"(expected 0x{container.Schema.SchemaHash:X8}, found 0x{schemaHash:X8}).");
                    }
                }
                else
                {
                    throw new DatabaseSchemaMismatchException(
                        $"Snapshot '{fileName}' contains unregistered table 0x{tableId.Value:X8}.");
                }
            }

            reader.VerifyEof();
            return reader.Lsn;
        }
        catch
        {
            foreach (ITableStorage table in tables.Values)
            {
                table.ClearAll();
            }

            throw;
        }
    }

    private List<(ulong Lsn, string FileName)> DiscoverSnapshots(bool deleteTemps)
    {
        IReadOnlyList<string> files = _device.ListFiles();
        List<(ulong Lsn, string FileName)> candidates = [];

        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (deleteTemps &&
                name.StartsWith("snap_", StringComparison.Ordinal) &&
                name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                _device.DeleteFile(name);
                continue;
            }

            if (name.StartsWith("snap_", StringComparison.Ordinal) &&
                name.EndsWith(".dat", StringComparison.Ordinal) &&
                name.Length == 29 &&
                ulong.TryParse(name.AsSpan(5, 20), NumberStyles.None, CultureInfo.InvariantCulture, out ulong lsnVal))
            {
                candidates.Add((lsnVal, name));
            }
        }

        candidates.Sort(static (a, b) => b.Lsn.CompareTo(a.Lsn));
        return candidates;
    }
}
