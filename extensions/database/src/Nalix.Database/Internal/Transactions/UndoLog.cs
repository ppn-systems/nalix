// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Transactions;

/// <summary>
/// Pre-allocated struct log recording reversible mutations during an active transaction
/// without intermediate byte-array serialization.
/// </summary>
/// <remarks>
/// Undoing works in memory, except that a page the transaction changed and that was evicted before its end must come back from the
/// swap file. If an undo step fails anyway, the tables hold part of a failed transaction: <see cref="Failure"/> is then set for
/// good and the data source refuses to read, write or checkpoint them until it is reopened from disk.
/// </remarks>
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

    /// <summary>Gets the error that left the tables half changed, or <see langword="null"/> while they are consistent.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>Records that a change or an undo stopped half-way, so the tables in memory can no longer be trusted.</summary>
    public void MarkFailed(Exception exception) => this.Failure ??= exception;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ThrowIfFailed()
    {
        if (this.Failure is not null)
        {
            ThrowFailed(this.Failure);
        }
    }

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

    /// <summary>
    /// Undoes every change after <paramref name="savepoint"/>. Never throws: it runs while the failure of the transaction is on its
    /// way to the caller, and an undo step that fails is kept in <see cref="Failure"/>.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Any failed undo step leaves the tables half changed and is recorded in Failure.")]
    public void RollbackTo(int savepoint, bool skipEphemeral = false)
    {
        if (this.Failure is null)
        {
            try
            {
                this.UndoTo(savepoint, skipEphemeral);
            }
            catch (Exception ex)
            {
                this.MarkFailed(ex);
            }
        }

        _count = savepoint;
    }

    public void Clear() => _count = 0;

    private void UndoTo(int savepoint, bool skipEphemeral)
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
    }

    [DoesNotReturn]
    private static void ThrowFailed(Exception failure)
        => throw new InvalidOperationException(
            "A failed transaction could not be undone completely, so the tables in memory are not consistent and this data source " +
            "no longer reads, writes or checkpoints them. Dispose and reopen it: the committed state on disk is intact. " +
            "The inner exception is the error that stopped the undo.",
            failure);

    private void Add(in UndoEntry entry)
    {
        if (_count == _entries.Length)
        {
            Array.Resize(ref _entries, _entries.Length * 2);
        }

        _entries[_count++] = entry;
    }
}
