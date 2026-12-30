// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Globalization;
using Nalix.Codec.Extensions;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Tables;
using Nalix.Environment.Hashing;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// Writes and restores point-in-time checksummed database snapshots using pooled buffers,
/// <see cref="DataWriter"/>, <see cref="DataReader"/>, and <see cref="XxHash32"/>.
/// </summary>
internal sealed class SnapshotStore
{
    private const int HeaderSize = 20;
    private const byte SnapshotVersion = 1;
    private static ReadOnlySpan<byte> SnapshotMagic => "NLXSNP"u8;

    private readonly IStorageDevice _device;

    public SnapshotStore(IStorageDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
    }

    public void CreateSnapshot(LogSequenceNumber lsn, IReadOnlyCollection<ITableStorage> tables)
    {
        ArgumentNullException.ThrowIfNull(tables);

        int persistentCount = 0;
        int totalSize = HeaderSize + 4;

        foreach (ITableStorage table in tables)
        {
            if (table.Schema.IsEphemeral)
            {
                continue;
            }

            persistentCount++;
            totalSize += 16 + table.GetSnapshotPayloadSize(out _);
        }

        byte[] buffer = BufferLease.ByteArrayPool.Rent(totalSize);
        try
        {
            Span<byte> span = buffer.AsSpan(0, totalSize);
            SnapshotMagic.CopyTo(span[..6]);
            span[6] = SnapshotVersion;
            span[7] = 0;
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(8, 8), lsn.Value);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), persistentCount);

            if (totalSize > HeaderSize + 4)
            {
                DataWriter writer = new(span.Slice(HeaderSize, totalSize - HeaderSize - 4));
                foreach (ITableStorage table in tables)
                {
                    if (table.Schema.IsEphemeral)
                    {
                        continue;
                    }

                    _ = table.GetSnapshotPayloadSize(out int rowCount);
                    writer.Write(table.Schema.Id.Value);
                    writer.Write(table.NextAutoIncrementValue);
                    writer.Write(rowCount);
                    table.WriteSnapshotRows(ref writer);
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
        finally
        {
            BufferLease.ByteArrayPool.Return(buffer);
        }
    }

    public bool TryLoadLatestValidSnapshot(
        Dictionary<TableId, ITableStorage> tables,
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
        int length = checked((int)file.Length);
        if (length < HeaderSize + 4)
        {
            throw new DatabaseCorruptionException($"Snapshot '{latestFile}' is truncated.");
        }

        byte[] data = BufferLease.ByteArrayPool.Rent(length);
        try
        {
            Span<byte> span = data.AsSpan(0, length);
            int read = file.ReadAt(0L, span);
            if (read != length)
            {
                throw new DatabaseCorruptionException($"Snapshot '{latestFile}' could not be read completely.");
            }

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
            DataReader reader = new(span.Slice(HeaderSize, length - HeaderSize - 4));

            for (int t = 0; t < tableCount; t++)
            {
                if (reader.BytesRemaining < 16)
                {
                    throw new DatabaseCorruptionException($"Snapshot '{latestFile}' table header is truncated.");
                }

                TableId tableId = new(reader.ReadUInt32());
                ulong nextAutoInc = reader.ReadUInt64();
                int rowCount = reader.ReadInt32();

                if (tables.TryGetValue(tableId, out ITableStorage? container))
                {
                    container.ReadSnapshotRows(ref reader, rowCount, nextAutoInc);
                }
                else
                {
                    for (int r = 0; r < rowCount; r++)
                    {
                        int rowLen = reader.ReadInt32();
                        if (reader.IsFailed || rowLen < 0 || rowLen > reader.BytesRemaining)
                        {
                            throw new DatabaseCorruptionException($"Snapshot '{latestFile}' row payload is truncated.");
                        }

                        reader.Advance(rowLen);
                    }
                }
            }

            snapshotLsn = new LogSequenceNumber(lsn);
            return true;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(data);
        }
    }
}
