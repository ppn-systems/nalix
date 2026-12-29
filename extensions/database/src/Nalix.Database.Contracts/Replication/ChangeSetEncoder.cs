// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Encodes and decodes logical replication change-set and snapshot row batches.
/// </summary>
public static class ChangeSetEncoder
{
    /// <summary>
    /// Encodes a list of <see cref="ChangeSetEntry"/> items into a compact binary payload.
    /// </summary>
    public static byte[] Encode(IReadOnlyList<ChangeSetEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        int totalSize = 4;
        for (int i = 0; i < entries.Count; i++)
        {
            totalSize += 9 + entries[i].RowWireBytes.Length;
        }

        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span[..4], entries.Count);

        int offset = 4;
        for (int i = 0; i < entries.Count; i++)
        {
            ChangeSetEntry entry = entries[i];
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), entry.TableId.Value);
            span[offset + 4] = (byte)entry.Action;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset + 5, 4), entry.RowWireBytes.Length);
            entry.RowWireBytes.Span.CopyTo(span.Slice(offset + 9, entry.RowWireBytes.Length));
            offset += 9 + entry.RowWireBytes.Length;
        }

        return buffer;
    }

    /// <summary>
    /// Decodes a binary change-set payload produced by <see cref="Encode"/>.
    /// </summary>
    public static IReadOnlyList<ChangeSetEntry> Decode(ReadOnlyMemory<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return [];
        }

        ReadOnlySpan<byte> span = payload.Span;
        int count = BinaryPrimitives.ReadInt32LittleEndian(span[..4]);
        ChangeSetEntry[] entries = new ChangeSetEntry[count];
        int offset = 4;

        for (int i = 0; i < count; i++)
        {
            TableId tableId = new(BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4)));
            ReplicationAction action = (ReplicationAction)span[offset + 4];
            int rowLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset + 5, 4));
            offset += 9;

            ReadOnlyMemory<byte> rowSlice = payload.Slice(offset, rowLen);
            offset += rowLen;
            entries[i] = new ChangeSetEntry(tableId, action, rowSlice);
        }

        return entries;
    }

    /// <summary>
    /// Encodes a slice of snapshot row entries into a chunk payload.
    /// </summary>
    public static byte[] EncodeSnapshotRows(IReadOnlyList<ChangeSetEntry> rows, int startIndex, int count)
    {
        ArgumentNullException.ThrowIfNull(rows);

        if (count == 0)
        {
            return [];
        }

        int totalSize = 4;
        for (int i = 0; i < count; i++)
        {
            totalSize += 4 + rows[startIndex + i].RowWireBytes.Length;
        }

        byte[] buffer = new byte[totalSize];
        Span<byte> span = buffer.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span[..4], count);

        int offset = 4;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> rowBytes = rows[startIndex + i].RowWireBytes.Span;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), rowBytes.Length);
            rowBytes.CopyTo(span.Slice(offset + 4, rowBytes.Length));
            offset += 4 + rowBytes.Length;
        }

        return buffer;
    }

    /// <summary>
    /// Decodes a snapshot chunk payload produced by <see cref="EncodeSnapshotRows"/>.
    /// </summary>
    public static IReadOnlyList<ReadOnlyMemory<byte>> DecodeSnapshotRows(ReadOnlyMemory<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return [];
        }

        ReadOnlySpan<byte> span = payload.Span;
        int count = BinaryPrimitives.ReadInt32LittleEndian(span[..4]);
        ReadOnlyMemory<byte>[] rows = new ReadOnlyMemory<byte>[count];
        int offset = 4;

        for (int i = 0; i < count; i++)
        {
            int rowLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4));
            offset += 4;
            rows[i] = payload.Slice(offset, rowLen);
            offset += rowLen;
        }

        return rows;
    }
}
