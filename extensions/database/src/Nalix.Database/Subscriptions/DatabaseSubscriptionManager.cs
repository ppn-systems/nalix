// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.InteropServices;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Internal.Subscriptions;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Queries;
using Nalix.Environment.Memory;

namespace Nalix.Database.Subscriptions;

/// <summary>
/// Manages real-time incremental table subscriptions delivering view-relative transitions
/// (<c>Insert</c>, <c>Update</c>, <c>Delete</c>) outside write locks after transaction commit.
/// </summary>
public sealed class DatabaseSubscriptionManager
{
    private readonly DatabaseDataSource _dataSource;
    private readonly Lock _dispatchGate = new();
    private int _activeCount;
    private bool _isDispatching;
    private bool _redispatchRequested;

    internal DatabaseSubscriptionManager(DatabaseDataSource dataSource)
        => _dataSource = dataSource;

    /// <summary>
    /// Gets a value indicating whether at least one active live subscription is registered.
    /// </summary>
    public bool HasActiveSubscriptions => Volatile.Read(ref _activeCount) > 0;

    /// <summary>
    /// Subscribes to incremental view transitions for <typeparamref name="TRow"/> matching <paramref name="filter"/>.
    /// </summary>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <param name="callback">Callback receiving committed view transitions.</param>
    /// <param name="filter">Optional zero-allocation row predicate; <see langword="null"/> matches all rows.</param>
    /// <param name="sendInitialSnapshot">Whether to emit all currently matching rows immediately as <see cref="ChangeAction.Insert"/>.</param>
    /// <returns>An <see cref="IDisposable"/> token that unsubscribes when disposed.</returns>
    public IDisposable Subscribe<TRow>(
        SubscriptionCallback<TRow> callback,
        RowPredicate<TRow>? filter = null,
        bool sendInitialSnapshot = false)
        where TRow : struct, ITableRow<TRow>
    {
        ArgumentNullException.ThrowIfNull(callback);

        List<RowChange<TRow>>? initial = null;
        LogSequenceNumber initialLsn = LogSequenceNumber.Zero;

        lock (_dispatchGate)
        {
            IDisposable? pending = null;
            try
            {
                _dataSource.EnterSubscriptionRegistration(out IRowTableStorage<TRow> table, out initialLsn);
                try
                {
                    TableSubscriptionHub<TRow> hub = table.GetOrCreateSubscriptionHub();
                    pending = hub.AddPredicate(initialLsn, filter, callback, this.DecrementActiveCount);
                    _ = Interlocked.Increment(ref _activeCount);

                    if (sendInitialSnapshot)
                    {
                        initial = CollectMatchingRows(table, filter);
                    }
                }
                finally
                {
                    _dataSource.ExitSubscriptionRegistration();
                }

                if (initial is { Count: > 0 })
                {
                    callback(initialLsn, CollectionsMarshal.AsSpan(initial));
                }

                IDisposable handle = pending;
                pending = null;
                return handle;
            }
            finally
            {
                // A failed initial snapshot must not leave a live subscription without a handle.
                pending?.Dispose();
            }
        }
    }

    /// <summary>
    /// Subscribes to incremental view transitions for <typeparamref name="TRow"/> using a stateful predicate.
    /// </summary>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <typeparam name="TState">The caller state type.</typeparam>
    /// <param name="state">The caller state forwarded to <paramref name="filter"/>.</param>
    /// <param name="filter">The stateful row predicate.</param>
    /// <param name="callback">Callback receiving committed view transitions.</param>
    /// <param name="sendInitialSnapshot">Whether to emit all currently matching rows immediately as <see cref="ChangeAction.Insert"/>.</param>
    /// <returns>An <see cref="IDisposable"/> token that unsubscribes when disposed.</returns>
    public IDisposable Subscribe<TRow, TState>(
        TState state,
        StatefulRowPredicate<TRow, TState> filter,
        SubscriptionCallback<TRow> callback,
        bool sendInitialSnapshot = false)
        where TRow : struct, ITableRow<TRow>
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(callback);

        List<RowChange<TRow>>? initial = null;
        LogSequenceNumber initialLsn = LogSequenceNumber.Zero;

        lock (_dispatchGate)
        {
            IDisposable? pending = null;
            try
            {
                _dataSource.EnterSubscriptionRegistration(out IRowTableStorage<TRow> table, out initialLsn);
                try
                {
                    TableSubscriptionHub<TRow> hub = table.GetOrCreateSubscriptionHub();
                    pending = hub.AddStatefulPredicate(initialLsn, state, filter, callback, this.DecrementActiveCount);
                    _ = Interlocked.Increment(ref _activeCount);

                    if (sendInitialSnapshot)
                    {
                        initial = [];
                        foreach (TRow row in table.Scan())
                        {
                            if (filter(in row, state))
                            {
                                initial.Add(new RowChange<TRow>(ChangeAction.Insert, row));
                            }
                        }
                    }
                }
                finally
                {
                    _dataSource.ExitSubscriptionRegistration();
                }

                if (initial is { Count: > 0 })
                {
                    callback(initialLsn, CollectionsMarshal.AsSpan(initial));
                }

                IDisposable handle = pending;
                pending = null;
                return handle;
            }
            finally
            {
                // A failed initial snapshot must not leave a live subscription without a handle.
                pending?.Dispose();
            }
        }
    }

    /// <summary>
    /// Subscribes with <c>O(1)</c> hash routing to rows whose <paramref name="selector"/> column equals <paramref name="value"/>.
    /// </summary>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <typeparam name="TColumn">The topic column type.</typeparam>
    /// <param name="selector">Extracts the topic column from a row.</param>
    /// <param name="value">The exact topic column value to observe.</param>
    /// <param name="callback">Callback receiving committed view transitions.</param>
    /// <param name="sendInitialSnapshot">Whether to emit all currently matching rows immediately as <see cref="ChangeAction.Insert"/>.</param>
    /// <returns>An <see cref="IDisposable"/> token that unsubscribes when disposed.</returns>
    public IDisposable SubscribeByColumn<TRow, TColumn>(
        ColumnValueSelector<TRow, TColumn> selector,
        TColumn value,
        SubscriptionCallback<TRow> callback,
        bool sendInitialSnapshot = false)
        where TRow : struct, ITableRow<TRow>
        where TColumn : notnull
    {
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(callback);

        List<RowChange<TRow>>? initial = null;
        LogSequenceNumber initialLsn = LogSequenceNumber.Zero;

        lock (_dispatchGate)
        {
            IDisposable? pending = null;
            try
            {
                _dataSource.EnterSubscriptionRegistration(out IRowTableStorage<TRow> table, out initialLsn);
                try
                {
                    TableSubscriptionHub<TRow> hub = table.GetOrCreateSubscriptionHub();
                    pending = hub.AddByColumn(initialLsn, selector, value, callback, this.DecrementActiveCount);
                    _ = Interlocked.Increment(ref _activeCount);

                    if (sendInitialSnapshot)
                    {
                        initial = [];
                        foreach (TRow row in table.Scan())
                        {
                            if (EqualityComparer<TColumn>.Default.Equals(selector(in row), value))
                            {
                                initial.Add(new RowChange<TRow>(ChangeAction.Insert, row));
                            }
                        }
                    }
                }
                finally
                {
                    _dataSource.ExitSubscriptionRegistration();
                }

                if (initial is { Count: > 0 })
                {
                    callback(initialLsn, CollectionsMarshal.AsSpan(initial));
                }

                IDisposable handle = pending;
                pending = null;
                return handle;
            }
            finally
            {
                // A failed initial snapshot must not leave a live subscription without a handle.
                pending?.Dispose();
            }
        }
    }

    /// <summary>
    /// Subscribes to wire-ready <c>ChangeBatchFormat</c> delta bytes for <typeparamref name="TRow"/> matching <paramref name="filter"/>.
    /// </summary>
    /// <typeparam name="TRow">The table row struct type.</typeparam>
    /// <param name="callback">Callback receiving serialized <c>ChangeBatchFormat</c> delta bytes.</param>
    /// <param name="filter">Optional zero-allocation row predicate; <see langword="null"/> matches all rows.</param>
    /// <param name="sendInitialSnapshot">Whether to emit all currently matching rows immediately as <see cref="ChangeAction.Insert"/>.</param>
    /// <returns>An <see cref="IDisposable"/> token that unsubscribes when disposed.</returns>
    public IDisposable SubscribeBinary<TRow>(
        BinarySubscriptionCallback callback,
        RowPredicate<TRow>? filter = null,
        bool sendInitialSnapshot = false)
        where TRow : struct, ITableRow<TRow>
    {
        ArgumentNullException.ThrowIfNull(callback);

        List<RowChange<TRow>>? initial = null;
        LogSequenceNumber initialLsn = LogSequenceNumber.Zero;

        lock (_dispatchGate)
        {
            IDisposable? pending = null;
            try
            {
                _dataSource.EnterSubscriptionRegistration(out IRowTableStorage<TRow> table, out initialLsn);
                try
                {
                    TableSubscriptionHub<TRow> hub = table.GetOrCreateSubscriptionHub();
                    pending = hub.AddBinaryPredicate(initialLsn, filter, callback, this.DecrementActiveCount);
                    _ = Interlocked.Increment(ref _activeCount);

                    if (sendInitialSnapshot)
                    {
                        initial = CollectMatchingRows(table, filter);
                    }
                }
                finally
                {
                    _dataSource.ExitSubscriptionRegistration();
                }

                if (initial is { Count: > 0 })
                {
                    int totalBytes = 0;
                    for (int i = 0; i < initial.Count; i++)
                    {
                        TRow row = initial[i].Row;
                        totalBytes = checked(totalBytes + ChangeBatchFormat.EntryHeaderSize + TRow.GetSerializedSize(in row));
                    }

                    using BufferLease lease = BufferLease.Rent(totalBytes);
                    DataWriter writer = new(lease.SpanFull);
                    try
                    {
                        for (int i = 0; i < initial.Count; i++)
                        {
                            TRow row = initial[i].Row;
                            int rowSize = TRow.GetSerializedSize(in row);
                            ChangeBatchFormat.WriteEntryHeader(ref writer, TRow.Schema.Id, ChangeAction.Insert, rowSize);
                            TRow.Write(ref writer, in row);
                        }

                        callback(initialLsn, lease.SpanFull[..writer.WrittenCount]);
                    }
                    finally
                    {
                        writer.Dispose();
                    }
                }

                IDisposable handle = pending;
                pending = null;
                return handle;
            }
            finally
            {
                // A failed initial snapshot must not leave a live subscription without a handle.
                pending?.Dispose();
            }
        }
    }

    internal void FlushCommittedDeltas(ITableStorage[] orderedTables)
    {
        if (!this.HasActiveSubscriptions)
        {
            return;
        }

        lock (_dispatchGate)
        {
            if (_isDispatching)
            {
                // A subscription callback on this thread committed a nested transaction. Its batch is
                // already queued on the hubs; the outer dispatch drains it once the current callbacks
                // return, so callbacks are never re-entered and batches stay in LSN order.
                _redispatchRequested = true;
                return;
            }

            _isDispatching = true;
            try
            {
                do
                {
                    _redispatchRequested = false;
                    for (int i = 0; i < orderedTables.Length; i++)
                    {
                        orderedTables[i].SubscriptionHub?.FlushCommitted();
                    }
                }
                while (_redispatchRequested);
            }
            finally
            {
                _redispatchRequested = false;
                _isDispatching = false;
            }
        }
    }

    private void DecrementActiveCount()
        => _ = Interlocked.Decrement(ref _activeCount);

    private static List<RowChange<TRow>> CollectMatchingRows<TRow>(
        IRowTableStorage<TRow> table,
        RowPredicate<TRow>? filter)
        where TRow : struct, ITableRow<TRow>
    {
        List<RowChange<TRow>> initial = [];
        foreach (TRow row in table.Scan())
        {
            if (filter is null || filter(in row))
            {
                initial.Add(new RowChange<TRow>(ChangeAction.Insert, row));
            }
        }

        return initial;
    }
}
