// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Internal.Subscriptions;
using Nalix.Database.Internal.Transactions;

namespace Nalix.Database.Internal.Tables;

/// <summary>
/// Row-typed internal table storage contract enabling single-<typeparamref name="TRow"/> snapshot and transaction operations
/// without requiring callers to repeat <c>TKey</c>.
/// </summary>
/// <typeparam name="TRow">The source-generated table row struct type.</typeparam>
internal interface IRowTableStorage<TRow> : ITableStorage
    where TRow : struct, ITableRow<TRow>
{
    bool TryFindByUniqueIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, out TRow row);

    int QueryByIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value, Span<TRow> destination);

    TableRowCursor<TRow> Scan();

    IndexRowCursor<TRow> QueryIndex<TColumn>(TableIndexHandle<TRow, TColumn> index, TColumn value);

    RangeRowCursor<TRow, TColumn> QueryRange<TColumn>(
        TableIndexHandle<TRow, TColumn> index,
        TColumn minValue,
        TColumn maxValue,
        bool includeMin,
        bool includeMax);

    int QueryTop<TColumn>(TableIndexHandle<TRow, TColumn> index, Span<TRow> destination, bool descending);

    int CopyAllTo(Span<TRow> destination);

    IReadOnlyList<TRow> QueryWhere(Predicate<TRow> predicate);

    TRow InsertRow(TRow row, UndoLog undoLog, ChangeLog changeLog);

    bool UpdateRow(in TRow row, UndoLog undoLog, ChangeLog changeLog);

    void UpsertRow(in TRow row, UndoLog undoLog, ChangeLog changeLog);

    bool DeleteRow(in TRow row, UndoLog undoLog, ChangeLog changeLog);

    void SeedIfAbsent(in TRow row, UndoLog undoLog, ChangeLog changeLog);

    bool TryGetSavedRow(int savedRowIndex, out TRow row);

    bool TryGetRowAtAddress(RowAddress address, out TRow row);

    TableSubscriptionHub<TRow> GetOrCreateSubscriptionHub();
}
