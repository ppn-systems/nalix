// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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
    private interface ISubscriptionEntry
    {
        void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow);

        void Discard();

        void Flush();
    }

    private interface IColumnTopicGroup
    {
        bool IsEmpty { get; }

        void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow);

        void Discard();

        void Flush();
    }

    private sealed class PredicateEntry(
        RowPredicate<TRow>? filter,
        SubscriptionCallback<TRow> callback) : ISubscriptionEntry
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;

        public void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow)
        {
            _stagedLsn = lsn;
            bool oldMatch = hadOld && (filter is null || filter(in oldRow));
            bool newMatch = hasNew && (filter is null || filter(in newRow));
            StageViewTransition(_staged, action, oldMatch, in oldRow, newMatch, in newRow);
        }

        public void Discard() => _staged.Clear();

        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                callback(_stagedLsn, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_staged));
            }
            finally
            {
                _staged.Clear();
            }
        }
    }

    private sealed class StatefulPredicateEntry<TState>(
        TState state,
        StatefulRowPredicate<TRow, TState> filter,
        SubscriptionCallback<TRow> callback) : ISubscriptionEntry
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;

        public void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow)
        {
            _stagedLsn = lsn;
            bool oldMatch = hadOld && filter(in oldRow, state);
            bool newMatch = hasNew && filter(in newRow, state);
            StageViewTransition(_staged, action, oldMatch, in oldRow, newMatch, in newRow);
        }

        public void Discard() => _staged.Clear();

        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                callback(_stagedLsn, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_staged));
            }
            finally
            {
                _staged.Clear();
            }
        }
    }

    private sealed class BinaryPredicateEntry(
        RowPredicate<TRow>? filter,
        BinarySubscriptionCallback callback) : ISubscriptionEntry
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;

        public void Stage(LogSequenceNumber lsn, ChangeAction action, bool hadOld, in TRow oldRow, bool hasNew, in TRow newRow)
        {
            _stagedLsn = lsn;
            bool oldMatch = hadOld && (filter is null || filter(in oldRow));
            bool newMatch = hasNew && (filter is null || filter(in newRow));
            StageViewTransition(_staged, action, oldMatch, in oldRow, newMatch, in newRow);
        }

        public void Discard() => _staged.Clear();

        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                int totalBytes = 0;
                for (int i = 0; i < _staged.Count; i++)
                {
                    TRow row = _staged[i].Row;
                    totalBytes += ChangeBatchFormat.EntryHeaderSize + TRow.GetSerializedSize(in row);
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

                    callback(_stagedLsn, lease.SpanFull[..writer.WrittenCount]);
                }
                finally
                {
                    writer.Dispose();
                }
            }
            finally
            {
                _staged.Clear();
            }
        }
    }

    private sealed class TopicSubscriber(SubscriptionCallback<TRow> callback)
    {
        private readonly List<RowChange<TRow>> _staged = [];
        private LogSequenceNumber _stagedLsn;

        public void AddStaged(LogSequenceNumber lsn, ChangeAction action, in TRow row)
        {
            _stagedLsn = lsn;
            _staged.Add(new RowChange<TRow>(action, row));
        }

        public void Discard() => _staged.Clear();

        public void Flush()
        {
            if (_staged.Count == 0)
            {
                return;
            }

            try
            {
                callback(_stagedLsn, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_staged));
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
        private readonly Dictionary<TColumn, List<TopicSubscriber>> _buckets = new();
        private readonly List<TopicSubscriber> _dirty = [];

        public bool IsEmpty => _buckets.Count == 0;

        public TopicSubscriber Add(TColumn key, SubscriptionCallback<TRow> callback)
        {
            if (!_buckets.TryGetValue(key, out List<TopicSubscriber>? list))
            {
                list = [];
                _buckets[key] = list;
            }

            TopicSubscriber sub = new(callback);
            list.Add(sub);
            return sub;
        }

        public bool Remove(TColumn key, TopicSubscriber sub)
        {
            if (_buckets.TryGetValue(key, out List<TopicSubscriber>? list) && list.Remove(sub))
            {
                if (list.Count == 0)
                {
                    _ = _buckets.Remove(key);
                }

                return true;
            }

            return false;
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

        public void Discard()
        {
            for (int i = 0; i < _dirty.Count; i++)
            {
                _dirty[i].Discard();
            }

            _dirty.Clear();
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
                _dirty.Clear();
            }
        }

        private void EmitToBucket(TColumn key, LogSequenceNumber lsn, ChangeAction action, in TRow row)
        {
            if (!_buckets.TryGetValue(key, out List<TopicSubscriber>? list))
            {
                return;
            }

            for (int i = 0; i < list.Count; i++)
            {
                TopicSubscriber sub = list[i];
                sub.AddStaged(lsn, action, in row);
                _dirty.Add(sub);
            }
        }
    }

    private readonly List<ISubscriptionEntry> _entries = [];
    private readonly Dictionary<object, IColumnTopicGroup> _topicGroups = new();

    public bool HasActiveSubscribers => _entries.Count > 0 || _topicGroups.Count > 0;

    public IDisposable AddPredicate(
        RowPredicate<TRow>? filter,
        SubscriptionCallback<TRow> callback,
        Action onRemoved)
    {
        PredicateEntry entry = new(filter, callback);
        _entries.Add(entry);
        return new SubscriptionHandle(() =>
        {
            if (_entries.Remove(entry))
            {
                onRemoved();
            }
        });
    }

    public IDisposable AddStatefulPredicate<TState>(
        TState state,
        StatefulRowPredicate<TRow, TState> filter,
        SubscriptionCallback<TRow> callback,
        Action onRemoved)
    {
        StatefulPredicateEntry<TState> entry = new(state, filter, callback);
        _entries.Add(entry);
        return new SubscriptionHandle(() =>
        {
            if (_entries.Remove(entry))
            {
                onRemoved();
            }
        });
    }

    public IDisposable AddBinaryPredicate(
        RowPredicate<TRow>? filter,
        BinarySubscriptionCallback callback,
        Action onRemoved)
    {
        BinaryPredicateEntry entry = new(filter, callback);
        _entries.Add(entry);
        return new SubscriptionHandle(() =>
        {
            if (_entries.Remove(entry))
            {
                onRemoved();
            }
        });
    }

    public IDisposable AddByColumn<TColumn>(
        ColumnValueSelector<TRow, TColumn> selector,
        TColumn key,
        SubscriptionCallback<TRow> callback,
        Action onRemoved)
        where TColumn : notnull
    {
        if (!_topicGroups.TryGetValue(selector, out IColumnTopicGroup? existing) ||
            existing is not ColumnTopicGroup<TColumn> group)
        {
            group = new ColumnTopicGroup<TColumn>(selector);
            _topicGroups[selector] = group;
        }

        TopicSubscriber sub = group.Add(key, callback);
        return new SubscriptionHandle(() =>
        {
            if (group.Remove(key, sub))
            {
                if (group.IsEmpty)
                {
                    _ = _topicGroups.Remove(selector);
                }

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

        for (int i = 0; i < _entries.Count; i++)
        {
            _entries[i].Stage(lsn, action, hadOld, in oldRow, hasNew, in newRow);
        }

        foreach (IColumnTopicGroup group in _topicGroups.Values)
        {
            group.Stage(lsn, action, hadOld, in oldRow, hasNew, in newRow);
        }
    }

    public void DiscardStaged()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            _entries[i].Discard();
        }

        foreach (IColumnTopicGroup group in _topicGroups.Values)
        {
            group.Discard();
        }
    }

    public void FlushStaged()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            _entries[i].Flush();
        }

        foreach (IColumnTopicGroup group in _topicGroups.Values)
        {
            group.Flush();
        }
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
