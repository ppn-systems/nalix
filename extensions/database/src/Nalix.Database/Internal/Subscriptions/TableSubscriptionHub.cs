// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Queries;
using Nalix.Database.Subscriptions;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Subscriptions;

internal sealed class TableSubscriptionHub<TRow>(IRowTableStorage<TRow> storage) : ITableSubscriptionHub
    where TRow : struct, ITableRow<TRow>
{
    private readonly record struct StagedRowMutation(
        LogSequenceNumber Lsn,
        ChangeAction Action,
        bool HadOld,
        TRow OldRow,
        bool HasNew,
        TRow NewRow);

    private interface ISubscriptionEntry
    {
        bool IsDisposed { get; }

        void MarkDisposed();

        void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow);

        void Flush();
    }

    private interface IColumnTopicGroup
    {
        bool IsEmpty { get; }

        void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow);

        void Flush();
    }

    private sealed class PredicateEntry(
        LogSequenceNumber startLsn,
        RowPredicate<TRow>? filter,
        SubscriptionCallback<TRow> callback) : ISubscriptionEntry
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;
        private volatile bool _isDisposed;

        public bool IsDisposed => _isDisposed;

        public void MarkDisposed() => _isDisposed = true;

        public void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow)
        {
            // Commits at or below startLsn were visible when this entry registered (and are in its
            // initial snapshot); their batches may still be queued, so skip them.
            if (_isDisposed || lsn <= startLsn)
            {
                return;
            }

            _stagedLsn = lsn;
            bool oldMatch = hadOld && (filter is null || filter(in oldRow));
            bool newMatch = hasNew && (filter is null || filter(in newRow));
            StageViewTransition(_staged, action, oldMatch, in oldRow, newMatch, in newRow);
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Faulty subscriber callbacks must not block other subscribers or fail committed transactions.")]
        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                if (!_isDisposed)
                {
                    callback(_stagedLsn, CollectionsMarshal.AsSpan(_staged));
                }
            }
            catch
            {
            }
            finally
            {
                _staged.Clear();
            }
        }
    }

    private sealed class StatefulPredicateEntry<TState>(
        LogSequenceNumber startLsn,
        TState state,
        StatefulRowPredicate<TRow, TState> filter,
        SubscriptionCallback<TRow> callback) : ISubscriptionEntry
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;
        private volatile bool _isDisposed;

        public bool IsDisposed => _isDisposed;

        public void MarkDisposed() => _isDisposed = true;

        public void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow)
        {
            if (_isDisposed || lsn <= startLsn)
            {
                return;
            }

            _stagedLsn = lsn;
            bool oldMatch = hadOld && filter(in oldRow, state);
            bool newMatch = hasNew && filter(in newRow, state);
            StageViewTransition(_staged, action, oldMatch, in oldRow, newMatch, in newRow);
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Faulty subscriber callbacks must not block other subscribers or fail committed transactions.")]
        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                if (!_isDisposed)
                {
                    callback(_stagedLsn, CollectionsMarshal.AsSpan(_staged));
                }
            }
            catch
            {
            }
            finally
            {
                _staged.Clear();
            }
        }
    }

    private sealed class BinaryPredicateEntry(
        LogSequenceNumber startLsn,
        RowPredicate<TRow>? filter,
        BinarySubscriptionCallback callback) : ISubscriptionEntry
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;
        private volatile bool _isDisposed;

        public bool IsDisposed => _isDisposed;

        public void MarkDisposed() => _isDisposed = true;

        public void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow)
        {
            if (_isDisposed || lsn <= startLsn)
            {
                return;
            }

            _stagedLsn = lsn;
            bool oldMatch = hadOld && (filter is null || filter(in oldRow));
            bool newMatch = hasNew && (filter is null || filter(in newRow));
            StageViewTransition(_staged, action, oldMatch, in oldRow, newMatch, in newRow);
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Faulty subscriber callbacks must not block other subscribers or fail committed transactions.")]
        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                if (_isDisposed)
                {
                    return;
                }

                int totalBytes = 0;
                for (int i = 0; i < _staged.Count; i++)
                {
                    TRow row = _staged[i].Row;
                    totalBytes = checked(totalBytes + ChangeBatchFormat.EntryHeaderSize + TRow.GetSerializedSize(in row));
                }

                using BufferLease lease = BufferLease.Rent(totalBytes);
                DataWriter writer = new(lease.SpanFull);
                try
                {
                    for (int i = 0; i < _staged.Count; i++)
                    {
                        RowChange<TRow> change = _staged[i];
                        TRow row = change.Row;
                        int rowSize = TRow.GetSerializedSize(in row);
                        ChangeBatchFormat.WriteEntryHeader(ref writer, TRow.Schema.Id, change.Action, rowSize);
                        TRow.Write(ref writer, in row);
                    }

                    if (!_isDisposed)
                    {
                        callback(_stagedLsn, lease.SpanFull[..writer.WrittenCount]);
                    }
                }
                finally
                {
                    writer.Dispose();
                }
            }
            catch
            {
            }
            finally
            {
                _staged.Clear();
            }
        }
    }

    private sealed class TopicSubscriber(LogSequenceNumber startLsn, SubscriptionCallback<TRow> callback)
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;
        private volatile bool _isDisposed;

        public bool IsDisposed => _isDisposed;

        public bool IsDirty { get; set; }

        public LogSequenceNumber StartLsn => startLsn;

        public void MarkDisposed() => _isDisposed = true;

        public void AddStaged(LogSequenceNumber lsn, ChangeAction action, in TRow row)
        {
            _stagedLsn = lsn;
            _staged.Add(new RowChange<TRow>(action, row));
        }

        public void Discard() => _staged.Clear();

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Faulty subscriber callbacks must not block other subscribers or fail committed transactions.")]
        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                if (!_isDisposed)
                {
                    callback(_stagedLsn, CollectionsMarshal.AsSpan(_staged));
                }
            }
            catch
            {
            }
            finally
            {
                _staged.Clear();
            }
        }
    }

    private sealed class ColumnTopicGroup<TColumn>(ColumnValueSelector<TRow, TColumn> selector) : IColumnTopicGroup
        where TColumn : notnull
    {
        private readonly ConcurrentDictionary<TColumn, TopicSubscriber[]> _buckets = new();
        private readonly List<TopicSubscriber> _dirty = [];

        public bool IsEmpty => _buckets.IsEmpty;

        public TopicSubscriber Add(TColumn key, LogSequenceNumber startLsn, SubscriptionCallback<TRow> callback)
        {
            TopicSubscriber sub = new(startLsn, callback);
            _ = _buckets.AddOrUpdate(
                key,
                static (_, s) => [s],
                static (_, existing, s) =>
                {
                    TopicSubscriber[] next = new TopicSubscriber[existing.Length + 1];
                    Array.Copy(existing, next, existing.Length);
                    next[existing.Length] = s;
                    return next;
                },
                sub);
            return sub;
        }

        public bool Remove(TColumn key, TopicSubscriber sub)
        {
            if (!_buckets.TryGetValue(key, out TopicSubscriber[]? existing))
            {
                return false;
            }

            int index = Array.IndexOf(existing, sub);
            if (index < 0)
            {
                return false;
            }

            sub.MarkDisposed();
            if (existing.Length == 1)
            {
                _ = _buckets.TryRemove(key, out _);
            }
            else
            {
                TopicSubscriber[] next = new TopicSubscriber[existing.Length - 1];
                if (index > 0)
                {
                    Array.Copy(existing, 0, next, 0, index);
                }

                if (index < existing.Length - 1)
                {
                    Array.Copy(existing, index + 1, next, index, existing.Length - index - 1);
                }

                _buckets[key] = next;
            }

            return true;
        }

        public void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow)
        {
            if (action == ChangeAction.Insert && hasNew)
            {
                TColumn key = selector(in newRow);
                this.EmitToBucket(key, lsn, ChangeAction.Insert, in newRow);
                return;
            }

            if (action == ChangeAction.Delete && hadOld)
            {
                TColumn key = selector(in oldRow);
                this.EmitToBucket(key, lsn, ChangeAction.Delete, in oldRow);
                return;
            }

            if (action == ChangeAction.Update && hadOld && hasNew)
            {
                TColumn oldKey = selector(in oldRow);
                TColumn newKey = selector(in newRow);
                if (EqualityComparer<TColumn>.Default.Equals(oldKey, newKey))
                {
                    this.EmitToBucket(newKey, lsn, ChangeAction.Update, in newRow);
                }
                else
                {
                    this.EmitToBucket(oldKey, lsn, ChangeAction.Delete, in oldRow);
                    this.EmitToBucket(newKey, lsn, ChangeAction.Insert, in newRow);
                }
            }
        }

        public void Flush()
        {
            try
            {
                for (int i = 0; i < _dirty.Count; i++)
                {
                    _dirty[i].Flush();
                }
            }
            finally
            {
                for (int i = 0; i < _dirty.Count; i++)
                {
                    TopicSubscriber sub = _dirty[i];
                    sub.IsDirty = false;
                    sub.Discard();
                }

                _dirty.Clear();
            }
        }

        private void EmitToBucket(TColumn key, LogSequenceNumber lsn, ChangeAction action, in TRow row)
        {
            // A row whose topic column is null belongs to no topic (keys can never be null).
            if (key is null || !_buckets.TryGetValue(key, out TopicSubscriber[]? list))
            {
                return;
            }

            for (int i = 0; i < list.Length; i++)
            {
                TopicSubscriber sub = list[i];
                if (sub.IsDisposed || lsn <= sub.StartLsn)
                {
                    continue;
                }

                sub.AddStaged(lsn, action, in row);
                if (!sub.IsDirty)
                {
                    sub.IsDirty = true;
                    _dirty.Add(sub);
                }
            }
        }
    }

    private readonly Lock _regGate = new();
    private readonly Lock _queueGate = new();
    private readonly List<StagedRowMutation> _uncommitted = [];
    private readonly Queue<StagedRowMutation[]> _committedQueue = new();
    private readonly Dictionary<object, IColumnTopicGroup> _topicGroupMap = new();
    private ISubscriptionEntry[] _entries = [];
    private IColumnTopicGroup[] _topicGroups = [];

    public bool HasActiveSubscribers
        => Volatile.Read(ref _entries).Length > 0 || Volatile.Read(ref _topicGroups).Length > 0;

    public IDisposable AddPredicate(
        LogSequenceNumber startLsn,
        RowPredicate<TRow>? filter,
        SubscriptionCallback<TRow> callback,
        Action onRemoved)
    {
        PredicateEntry entry = new(startLsn, filter, callback);
        return this.AddEntry(entry, onRemoved);
    }

    public IDisposable AddStatefulPredicate<TState>(
        LogSequenceNumber startLsn,
        TState state,
        StatefulRowPredicate<TRow, TState> filter,
        SubscriptionCallback<TRow> callback,
        Action onRemoved)
    {
        StatefulPredicateEntry<TState> entry = new(startLsn, state, filter, callback);
        return this.AddEntry(entry, onRemoved);
    }

    public IDisposable AddBinaryPredicate(
        LogSequenceNumber startLsn,
        RowPredicate<TRow>? filter,
        BinarySubscriptionCallback callback,
        Action onRemoved)
    {
        BinaryPredicateEntry entry = new(startLsn, filter, callback);
        return this.AddEntry(entry, onRemoved);
    }

    public IDisposable AddByColumn<TColumn>(
        LogSequenceNumber startLsn,
        ColumnValueSelector<TRow, TColumn> selector,
        TColumn key,
        SubscriptionCallback<TRow> callback,
        Action onRemoved)
        where TColumn : notnull
    {
        TopicSubscriber sub;
        ColumnTopicGroup<TColumn> group;

        lock (_regGate)
        {
            if (!_topicGroupMap.TryGetValue(selector, out IColumnTopicGroup? existing) ||
                existing is not ColumnTopicGroup<TColumn> typed)
            {
                typed = new ColumnTopicGroup<TColumn>(selector);
                _topicGroupMap[selector] = typed;
                IColumnTopicGroup[] current = _topicGroups;
                IColumnTopicGroup[] next = new IColumnTopicGroup[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = typed;
                Volatile.Write(ref _topicGroups, next);
            }

            group = typed;
            sub = group.Add(key, startLsn, callback);
        }

        return new SubscriptionHandle(() =>
        {
            bool removed;
            lock (_regGate)
            {
                removed = group.Remove(key, sub);
                if (removed && group.IsEmpty)
                {
                    _ = _topicGroupMap.Remove(selector);
                    Volatile.Write(ref _topicGroups, RemoveItem(_topicGroups, group));
                }
            }

            if (removed)
            {
                onRemoved();
            }
        });
    }

    public void StageRecord(LogSequenceNumber lsn, ChangeAction action, RowAddress address, int savedRowIndex)
    {
        if (!this.HasActiveSubscribers)
        {
            return;
        }

        TRow oldRow = default;
        bool hadOld = (action == ChangeAction.Delete || action == ChangeAction.Update) &&
            storage.TryGetSavedRow(savedRowIndex, out oldRow);

        TRow newRow = default;
        bool hasNew = (action == ChangeAction.Insert || action == ChangeAction.Update) &&
            storage.TryGetRowAtAddress(address, out newRow);

        _uncommitted.Add(new StagedRowMutation(lsn, action, hadOld, oldRow, hasNew, newRow));
    }

    public void CommitStaged()
    {
        if (_uncommitted.Count == 0)
        {
            return;
        }

        StagedRowMutation[] batch = [.. _uncommitted];
        _uncommitted.Clear();

        lock (_queueGate)
        {
            _committedQueue.Enqueue(batch);
        }
    }

    public void DiscardStaged() => _uncommitted.Clear();

    public void DiscardStaged(LogSequenceNumber lsn) => _uncommitted.RemoveAll(m => m.Lsn == lsn);

    public void FlushCommitted()
    {
        while (true)
        {
            StagedRowMutation[]? batch;
            lock (_queueGate)
            {
                if (!_committedQueue.TryDequeue(out batch))
                {
                    break;
                }
            }

            this.DispatchBatch(batch);
        }
    }

    private void DispatchBatch(StagedRowMutation[] batch)
    {
        int index = 0;
        while (index < batch.Length)
        {
            LogSequenceNumber groupLsn = batch[index].Lsn;
            int end = index + 1;
            while (end < batch.Length && batch[end].Lsn == groupLsn)
            {
                end++;
            }

            ISubscriptionEntry[] entries = Volatile.Read(ref _entries);
            IColumnTopicGroup[] topicGroups = Volatile.Read(ref _topicGroups);

            for (int k = index; k < end; k++)
            {
                StagedRowMutation m = batch[k];
                TRow oldRow = m.OldRow;
                TRow newRow = m.NewRow;
                for (int i = 0; i < entries.Length; i++)
                {
                    StageEntry(entries[i], in m, in oldRow, in newRow);
                }

                for (int i = 0; i < topicGroups.Length; i++)
                {
                    StageTopicGroup(topicGroups[i], in m, in oldRow, in newRow);
                }
            }

            for (int i = 0; i < entries.Length; i++)
            {
                entries[i].Flush();
            }

            for (int i = 0; i < topicGroups.Length; i++)
            {
                topicGroups[i].Flush();
            }

            index = end;
        }
    }

    // Filters and column selectors are user code that runs after the commit is durable, so a throwing
    // one is treated like a throwing callback: that subscriber misses the change and nobody else is affected.
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Faulty subscriber filters must not block other subscribers or fail committed transactions.")]
    private static void StageEntry(ISubscriptionEntry entry, in StagedRowMutation m, in TRow oldRow, in TRow newRow)
    {
        try
        {
            entry.Stage(m.Lsn, m.Action, m.HadOld, in oldRow, m.HasNew, in newRow);
        }
        catch
        {
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Faulty column selectors must not block other subscribers or fail committed transactions.")]
    private static void StageTopicGroup(IColumnTopicGroup group, in StagedRowMutation m, in TRow oldRow, in TRow newRow)
    {
        try
        {
            group.Stage(m.Lsn, m.Action, m.HadOld, in oldRow, m.HasNew, in newRow);
        }
        catch
        {
        }
    }

    private SubscriptionHandle AddEntry(ISubscriptionEntry entry, Action onRemoved)
    {
        lock (_regGate)
        {
            ISubscriptionEntry[] current = _entries;
            ISubscriptionEntry[] next = new ISubscriptionEntry[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[current.Length] = entry;
            Volatile.Write(ref _entries, next);
        }

        return new SubscriptionHandle(() =>
        {
            bool removed;
            lock (_regGate)
            {
                entry.MarkDisposed();
                ISubscriptionEntry[] current = _entries;
                ISubscriptionEntry[] next = RemoveItem(current, entry);
                removed = !ReferenceEquals(next, current);
                if (removed)
                {
                    Volatile.Write(ref _entries, next);
                }
            }

            if (removed)
            {
                onRemoved();
            }
        });
    }

    private static T[] RemoveItem<T>(T[] array, T item)
        where T : class
    {
        int index = Array.IndexOf(array, item);
        if (index < 0)
        {
            return array;
        }

        if (array.Length == 1)
        {
            return [];
        }

        T[] next = new T[array.Length - 1];
        if (index > 0)
        {
            Array.Copy(array, 0, next, 0, index);
        }

        if (index < array.Length - 1)
        {
            Array.Copy(array, index + 1, next, index, array.Length - index - 1);
        }

        return next;
    }

    private static void StageViewTransition(
        List<RowChange<TRow>> staged,
        ChangeAction action,
        bool oldMatch,
        in TRow oldRow,
        bool newMatch,
        in TRow newRow)
    {
        if (action == ChangeAction.Insert)
        {
            if (newMatch)
            {
                staged.Add(new RowChange<TRow>(ChangeAction.Insert, newRow));
            }
        }
        else if (action == ChangeAction.Delete)
        {
            if (oldMatch)
            {
                staged.Add(new RowChange<TRow>(ChangeAction.Delete, oldRow));
            }
        }
        else if (action == ChangeAction.Update)
        {
            if (!oldMatch && newMatch)
            {
                staged.Add(new RowChange<TRow>(ChangeAction.Insert, newRow));
            }
            else if (oldMatch && !newMatch)
            {
                staged.Add(new RowChange<TRow>(ChangeAction.Delete, oldRow));
            }
            else if (oldMatch && newMatch)
            {
                staged.Add(new RowChange<TRow>(ChangeAction.Update, newRow));
            }
        }
    }

    private sealed class SubscriptionHandle(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }
}
