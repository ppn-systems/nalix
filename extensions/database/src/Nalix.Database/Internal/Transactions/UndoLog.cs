// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Transactions;

/// <summary>
/// Pre-allocated struct log recording reversible mutations during an active transaction
/// without intermediate byte-array serialization.
/// </summary>
internal sealed class UndoLog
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
        ITableStorage table,
        RowAddress address,
        int savedRowIndex,
        ulong previousAutoInc)
    {
        public readonly UndoKind Kind = kind;
        public readonly ITableStorage Table = table;
        public readonly RowAddress Address = address;
        public readonly int SavedRowIndex = savedRowIndex;
        public readonly ulong PreviousAutoInc = previousAutoInc;
    }

    private UndoEntry[] _entries = new UndoEntry[64];
    private int _count;

    public int Count => _count;

    public void RecordInsert(ITableStorage table, RowAddress address)
        => this.Add(new UndoEntry(UndoKind.Insert, table, address, -1, 0UL));

    public void RecordUpdate(ITableStorage table, RowAddress address, int savedRowIndex)
        => this.Add(new UndoEntry(UndoKind.Update, table, address, savedRowIndex, 0UL));

    public void RecordDelete(ITableStorage table, RowAddress address, int savedRowIndex)
        => this.Add(new UndoEntry(UndoKind.Delete, table, address, savedRowIndex, 0UL));

    public void RecordAutoIncrementWatermark(ITableStorage table, ulong previousValue)
        => this.Add(new UndoEntry(UndoKind.AutoIncrementWatermark, table, RowAddress.Null, -1, previousValue));

    public void RollbackAll(bool skipEphemeral = false)
        => this.RollbackTo(0, skipEphemeral);

    public void RollbackTo(int savepoint, bool skipEphemeral = false)
    {
        for (int i = _count - 1; i >= savepoint; i--)
        {
            UndoEntry entry = _entries[i];
            if (skipEphemeral && entry.Table.Schema.IsEphemeral)
            {
                continue;
            }

            switch (entry.Kind)
            {
                case UndoKind.Insert:
                    entry.Table.UndoInsert(entry.Address);
                    break;
                case UndoKind.Update:
                    entry.Table.UndoUpdate(entry.Address, entry.SavedRowIndex);
                    break;
                case UndoKind.Delete:
                    entry.Table.UndoDelete(entry.Address, entry.SavedRowIndex);
                    break;
                case UndoKind.AutoIncrementWatermark:
                    entry.Table.SetNextAutoIncrementValue(entry.PreviousAutoInc);
                    break;
                default:
                    break;
            }
        }

        _count = savepoint;
    }

    public void Clear() => _count = 0;

    private void Add(in UndoEntry entry)
    {
        if (_count == _entries.Length)
        {
            Array.Resize(ref _entries, _entries.Length * 2);
        }

        _entries[_count++] = entry;
    }
}
