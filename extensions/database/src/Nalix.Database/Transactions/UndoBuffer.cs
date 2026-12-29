// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Tables;

namespace Nalix.Database.Transactions;

/// <summary>
/// Records reversible fixed-byte and auto-increment mutations during an active transaction
/// so failed transactions roll back atomically in memory.
/// </summary>
internal sealed class UndoBuffer
{
    internal enum UndoKind : byte
    {
        Insert = 1,
        Update = 2,
        Delete = 3,
        AutoIncrementWatermark = 4
    }

    private readonly struct UndoEntry(
        UndoKind kind,
        ITableContainer table,
        RowAddress address,
        int dataOffset,
        int dataLength,
        ulong previousAutoInc)
    {
        public readonly UndoKind Kind = kind;
        public readonly ITableContainer Table = table;
        public readonly RowAddress Address = address;
        public readonly int DataOffset = dataOffset;
        public readonly int DataLength = dataLength;
        public readonly ulong PreviousAutoInc = previousAutoInc;
    }

    private readonly List<UndoEntry> _entries = [];
    private byte[] _scratch = new byte[4096];
    private int _scratchOffset;

    public void RecordInsert(ITableContainer table, RowAddress address)
        => _entries.Add(new UndoEntry(UndoKind.Insert, table, address, 0, 0, 0UL));

    public void RecordUpdate(ITableContainer table, RowAddress address, ReadOnlySpan<byte> oldFixedBytes)
    {
        int offset = this.APPEND_BYTES(oldFixedBytes);
        _entries.Add(new UndoEntry(UndoKind.Update, table, address, offset, oldFixedBytes.Length, 0UL));
    }

    public void RecordDelete(ITableContainer table, RowAddress address, ReadOnlySpan<byte> oldFixedBytes)
    {
        int offset = this.APPEND_BYTES(oldFixedBytes);
        _entries.Add(new UndoEntry(UndoKind.Delete, table, address, offset, oldFixedBytes.Length, 0UL));
    }

    public void RecordAutoIncrementWatermark(ITableContainer table, ulong previousValue)
        => _entries.Add(new UndoEntry(UndoKind.AutoIncrementWatermark, table, RowAddress.Null, 0, 0, previousValue));

    public void RollbackAll()
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            UndoEntry entry = _entries[i];
            switch (entry.Kind)
            {
                case UndoKind.Insert:
                    entry.Table.UndoInsert(entry.Address);
                    break;
                case UndoKind.Update:
                    entry.Table.UndoUpdate(entry.Address, _scratch.AsSpan(entry.DataOffset, entry.DataLength));
                    break;
                case UndoKind.Delete:
                    entry.Table.UndoDelete(entry.Address, _scratch.AsSpan(entry.DataOffset, entry.DataLength));
                    break;
                case UndoKind.AutoIncrementWatermark:
                    entry.Table.SetNextAutoIncrementValue(entry.PreviousAutoInc);
                    break;
                default:
                    break;
            }
        }

        this.Clear();
    }

    public void Clear()
    {
        _entries.Clear();
        _scratchOffset = 0;
    }

    private int APPEND_BYTES(ReadOnlySpan<byte> bytes)
    {
        int required = _scratchOffset + bytes.Length;
        if (required > _scratch.Length)
        {
            int newSize = Math.Max(_scratch.Length * 2, required);
            Array.Resize(ref _scratch, newSize);
        }

        int offset = _scratchOffset;
        bytes.CopyTo(_scratch.AsSpan(offset, bytes.Length));
        _scratchOffset += bytes.Length;
        return offset;
    }
}
