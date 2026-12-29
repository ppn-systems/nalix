// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Tables;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Snapshots;

/// <summary>
/// Writes and restores point-in-time checksummed database snapshots for fast crash recovery
/// and WAL segment compaction.
/// </summary>
internal sealed class SnapshotRepository
{
    private const int HeaderSize = 20;
    private const byte SnapshotVersion = 1;
    private static ReadOnlySpan<byte> SnapshotMagic => "NLXSNP"u8;

    private readonly IStorageDevice _device;

    public SnapshotRepository(IStorageDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
    }

    public void CreateSnapshot(LogSequenceNumber lsn, IReadOnlyCollection<ITableContainer> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);

        List<ITableContainer> persistentTables = [];
        foreach (ITableContainer table in tables)
        {
            if (!table.Schema.IsEphemeral)
            {
                persistentTables.Add(table);
            }
        }

        int totalSize = HeaderSize + 4; // header + trailing crc
        List<(ITableContainer Table, List<byte[]> Rows)> exported = new(persistentTables.Count);

        for (int i = 0; i < persistentTables.Count; i++)
        {
            ITableContainer table = persistentTables[i];
            List<byte[]> rows = [];
            table.ExportSnapshotRows(rows);
            exported.Add((table, rows));

            totalSize += 16; // TableId (4) + NextAutoInc (8) + RowCount (4)
            for (int r = 0; r < rows.Count; r++)
            {
                totalSize += 4 + rows[r].Length;
            }
        }

        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer.AsSpan();

        SnapshotMagic.CopyTo(span[..6]);
        span[6] = SnapshotVersion;
        span[7] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(8, 8), lsn.Value);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), exported.Count);

        int offset = HeaderSize;
        for (int i = 0; i < exported.Count; i++)
        {
            (ITableContainer table, List<byte[]> rows) = exported[i];
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), table.Schema.Id.Value);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset + 4, 8), table.NextAutoIncrementValue);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 12, 4), rows.Count);
            offset += 16;

            for (int r = 0; r < rows.Count; r++)
            {
                byte[] rowBytes = rows[r];
                BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), rowBytes.Length);
                rowBytes.AsSpan().CopyTo(span.Slice(offset + 4, rowBytes.Length));
                offset += 4 + rowBytes.Length;
            }
        }

        uint hash = XxHash32.Compute(span[..^4]);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(totalSize - 4, 4), hash);

        string tempName = string.Format(CultureInfo.InvariantCulture, "snap_{0:D20}.tmp", lsn.Value);
        string finalName = string.Format(CultureInfo.InvariantCulture, "snap_{0:D20}.dat", lsn.Value);

        using (IStorageFile file = _device.OpenFile(tempName, writable: true, truncate: true))
        {
            file.WriteAt(0L, span);
            file.Flush(flushToDisk: true);
        }

        _device.MoveFile(tempName, finalName, overwrite: true);
    }

    public bool TryLoadLatestValidSnapshot(
        Dictionary<TableId, ITableContainer> tables,
        out LogSequenceNumber snapshotLsn)
    {
        ArgumentNullException.ThrowIfNull(tables);

        IReadOnlyList<string> files = _device.ListFiles();
        List<(ulong Lsn, string FileName)> candidates = [];

        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (name.StartsWith("snap_", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal))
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

        if (candidates.Count == 0)
        {
            snapshotLsn = LogSequenceNumber.Zero;
            return false;
        }

        candidates.Sort(static (a, b) => b.Lsn.CompareTo(a.Lsn));
        (_, string latestFile) = candidates[0];

        using IStorageFile file = _device.OpenFile(latestFile, writable: false);
        long length = file.Length;
        if (length < HeaderSize + 4)
        {
            throw new DatabaseCorruptionException($"Snapshot '{latestFile}' is truncated.");
        }

        byte[] data = new byte[checked((int)length)];
        int read = file.ReadAt(0L, data);
        if (read != data.Length)
        {
            throw new DatabaseCorruptionException($"Snapshot '{latestFile}' could not be read completely.");
        }

        ReadOnlySpan<byte> span = data.AsSpan();
        if (!span[..6].SequenceEqual(SnapshotMagic) || span[6] != SnapshotVersion)
        {
            throw new DatabaseCorruptionException($"Snapshot '{latestFile}' has an invalid header.");
        }

        uint expectedHash = BinaryPrimitives.ReadUInt32LittleEndian(span[^4..]);
        uint actualHash = XxHash32.Compute(span[..^4]);
        if (actualHash != expectedHash)
        {
            throw new DatabaseCorruptionException($"Snapshot '{latestFile}' failed XxHash32 integrity check.");
        }

        ulong lsn = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(8, 8));
        int tableCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(16, 4));
        int offset = HeaderSize;

        for (int t = 0; t < tableCount; t++)
        {
            if (offset + 16 > span.Length - 4)
            {
                throw new DatabaseCorruptionException($"Snapshot '{latestFile}' table header is truncated.");
            }

            TableId tableId = new(BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)));
            ulong nextAutoInc = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(offset + 4, 8));
            int rowCount = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset + 12, 4));
            offset += 16;

            List<byte[]> rows = new(rowCount);
            for (int r = 0; r < rowCount; r++)
            {
                if (offset + 4 > span.Length - 4)
                {
                    throw new DatabaseCorruptionException($"Snapshot '{latestFile}' row length is truncated.");
                }

                int rowLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
                offset += 4;
                if (rowLen < 0 || offset + rowLen > span.Length - 4)
                {
                    throw new DatabaseCorruptionException($"Snapshot '{latestFile}' row payload is truncated.");
                }

                rows.Add(span.Slice(offset, rowLen).ToArray());
                offset += rowLen;
            }

            if (tables.TryGetValue(tableId, out ITableContainer? container))
            {
                container.ImportSnapshotRows(rows, nextAutoInc);
            }
        }

        snapshotLsn = new LogSequenceNumber(lsn);
        return true;
    }
}
