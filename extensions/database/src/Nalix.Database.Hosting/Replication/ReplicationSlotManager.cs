// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Abstractions.Networking;
using Nalix.Codec.Pooling;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Contracts.Messages;
using Nalix.Database.Contracts.Replication;
using Nalix.Runtime.Extensions;

namespace Nalix.Database.Hosting.Replication;

/// <summary>
/// Manages per-connection logical replication subscriptions, initial snapshot streaming,
/// catch-up replay from <see cref="WalCatchupBuffer"/>, and live change-set fan-out.
/// </summary>
internal sealed class ReplicationSlotManager : IDisposable
{
    private readonly record struct SlotKey(ulong ConnectionId, uint SubscriptionId);

    private sealed class SubscriptionSlot(
        IConnection connection,
        uint subscriptionId,
        TableId tableId)
    {
        public readonly IConnection Connection = connection;
        public readonly uint SubscriptionId = subscriptionId;
        public readonly TableId TableId = tableId;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<SlotKey, SubscriptionSlot> _slots = new();
    private readonly Dictionary<ulong, (IConnection Connection, EventHandler<IConnectionEventArgs> Handler)> _connectionHandlers = new();
    private readonly DatabaseDataSource _dataSource;
    private readonly WalCatchupBuffer _catchupBuffer;
    private readonly Func<IConnection, ReplicationChangeSet, CancellationToken, ValueTask> _packetSender;
    private bool _disposed;

    public ReplicationSlotManager(
        DatabaseDataSource dataSource,
        WalCatchupBuffer catchupBuffer,
        Func<IConnection, ReplicationChangeSet, CancellationToken, ValueTask>? packetSender = null)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(catchupBuffer);

        _dataSource = dataSource;
        _catchupBuffer = catchupBuffer;
        _packetSender = packetSender ?? (static (conn, pkt, ct) => conn.SendAsync(pkt, enableEncrypt: !conn.Secret.IsZero, ct: ct));
        _dataSource.SetCommitObserver(this.ON_COMMITTED);
    }

    public async IAsyncEnumerable<ReplicationSnapshotChunk> SubscribeAsync(
        IConnection connection,
        SubscriptionId subscriptionId,
        TableId tableId,
        LogSequenceNumber resumeFromLsn,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ObjectDisposedException.ThrowIf(_disposed, this);

        this.REGISTER_SLOT(connection, subscriptionId, tableId);

        if (resumeFromLsn > LogSequenceNumber.Zero &&
            _catchupBuffer.TryGetCommitsAfter(resumeFromLsn, out IReadOnlyList<WalCatchupBuffer.BufferedCommit> missed))
        {
            for (int i = 0; i < missed.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WalCatchupBuffer.BufferedCommit commit = missed[i];
                List<ChangeSetEntry> tableEntries = FILTER_ENTRIES(commit.Entries, tableId);
                if (tableEntries.Count > 0)
                {
                    await this.SEND_CHANGE_SET_ASYNC(connection, commit.Lsn, tableEntries, cancellationToken).ConfigureAwait(false);
                }
            }

            yield return CREATE_CHUNK(
                subscriptionId.Value,
                tableId.Value,
                _dataSource.CurrentLsn.Value,
                rowCount: 0U,
                ReadOnlyMemory<byte>.Empty,
                isEndOfStream: true);
            yield break;
        }

        LogSequenceNumber snapshotLsn = _dataSource.CurrentLsn;
        IReadOnlyList<ChangeSetEntry> rows = _dataSource.ExportTableSnapshotEntries(tableId);

        if (rows.Count == 0)
        {
            yield return CREATE_CHUNK(
                subscriptionId.Value,
                tableId.Value,
                snapshotLsn.Value,
                rowCount: 0U,
                ReadOnlyMemory<byte>.Empty,
                isEndOfStream: true);
            yield break;
        }

        const int ChunkSize = 128;
        int offset = 0;
        while (offset < rows.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = Math.Min(ChunkSize, rows.Count - offset);
            bool isLast = offset + count >= rows.Count;
            byte[] payload = ChangeSetEncoder.EncodeSnapshotRows(rows, offset, count);

            yield return CREATE_CHUNK(
                subscriptionId.Value,
                tableId.Value,
                snapshotLsn.Value,
                (uint)count,
                payload,
                isLast);

            offset += count;
        }
    }

    public void Unsubscribe(IConnection connection, SubscriptionId subscriptionId)
    {
        ArgumentNullException.ThrowIfNull(connection);

        (IConnection Connection, EventHandler<IConnectionEventArgs> Handler)? detached = null;
        lock (_gate)
        {
            _ = _slots.Remove(new SlotKey(connection.ConnectionId, subscriptionId.Value));

            bool hasMoreForConnection = false;
            foreach (SlotKey key in _slots.Keys)
            {
                if (key.ConnectionId == connection.ConnectionId)
                {
                    hasMoreForConnection = true;
                    break;
                }
            }

            if (!hasMoreForConnection &&
                _connectionHandlers.Remove(connection.ConnectionId, out (IConnection Connection, EventHandler<IConnectionEventArgs> Handler) tracked))
            {
                detached = tracked;
            }
        }

        if (detached is { } handlerEntry)
        {
            handlerEntry.Connection.ConnectionClosed -= handlerEntry.Handler;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _dataSource.SetCommitObserver(null);

        List<(IConnection Connection, EventHandler<IConnectionEventArgs> Handler)> toDetach;
        lock (_gate)
        {
            toDetach = [.. _connectionHandlers.Values];
            _connectionHandlers.Clear();
            _slots.Clear();
        }

        for (int i = 0; i < toDetach.Count; i++)
        {
            toDetach[i].Connection.ConnectionClosed -= toDetach[i].Handler;
        }
    }

    private void REGISTER_SLOT(IConnection connection, SubscriptionId subscriptionId, TableId tableId)
    {
        SlotKey key = new(connection.ConnectionId, subscriptionId.Value);
        EventHandler<IConnectionEventArgs>? attachedHandler = null;

        lock (_gate)
        {
            _slots[key] = new SubscriptionSlot(connection, subscriptionId.Value, tableId);
            if (!_connectionHandlers.ContainsKey(connection.ConnectionId))
            {
                attachedHandler = (_, args) => this.ON_CONNECTION_CLOSED(args);
                _connectionHandlers[connection.ConnectionId] = (connection, attachedHandler);
            }
        }

        if (attachedHandler is not null)
        {
            connection.ConnectionClosed += attachedHandler;
            if (connection.IsClosing)
            {
                this.REMOVE_ALL_SLOTS(connection.ConnectionId);
            }
        }
    }

    private void ON_CONNECTION_CLOSED(IConnectionEventArgs args)
    {
        if (args.Connection is { } conn)
        {
            this.REMOVE_ALL_SLOTS(conn.ConnectionId);
        }
    }

    private void REMOVE_ALL_SLOTS(ulong connectionId)
    {
        (IConnection Connection, EventHandler<IConnectionEventArgs> Handler)? detached = null;

        lock (_gate)
        {
            List<SlotKey> toRemove = [];
            foreach (SlotKey key in _slots.Keys)
            {
                if (key.ConnectionId == connectionId)
                {
                    toRemove.Add(key);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                _ = _slots.Remove(toRemove[i]);
            }

            if (_connectionHandlers.Remove(connectionId, out (IConnection Connection, EventHandler<IConnectionEventArgs> Handler) tracked))
            {
                detached = tracked;
            }
        }

        if (detached is { } handlerEntry)
        {
            handlerEntry.Connection.ConnectionClosed -= handlerEntry.Handler;
        }
    }

    private void ON_COMMITTED(LogSequenceNumber lsn, IReadOnlyList<ChangeSetEntry> entries)
    {
        _catchupBuffer.RecordCommit(lsn, entries);

        List<(IConnection Connection, List<ChangeSetEntry> Entries)> deliveries = [];
        lock (_gate)
        {
            if (_slots.Count == 0)
            {
                return;
            }

            Dictionary<ulong, (IConnection Connection, List<ChangeSetEntry> Entries)> byConnection = new();
            foreach (SubscriptionSlot slot in _slots.Values)
            {
                List<ChangeSetEntry> matched = FILTER_ENTRIES(entries, slot.TableId);
                if (matched.Count == 0)
                {
                    continue;
                }

                if (!byConnection.TryGetValue(slot.Connection.ConnectionId, out (IConnection Connection, List<ChangeSetEntry> Entries) bucket))
                {
                    bucket = (slot.Connection, []);
                    byConnection[slot.Connection.ConnectionId] = bucket;
                }

                bucket.Entries.AddRange(matched);
            }

            foreach ((IConnection Connection, List<ChangeSetEntry> Entries) item in byConnection.Values)
            {
                deliveries.Add(item);
            }
        }

        for (int i = 0; i < deliveries.Count; i++)
        {
            (IConnection conn, List<ChangeSetEntry> connEntries) = deliveries[i];
            _ = this.SEND_CHANGE_SET_ASYNC(conn, lsn, connEntries, CancellationToken.None);
        }
    }

    private static ReplicationSnapshotChunk CREATE_CHUNK(
        uint subscriptionId,
        uint tableId,
        ulong snapshotLsn,
        uint rowCount,
        ReadOnlyMemory<byte> rowsPayload,
        bool isEndOfStream)
    {
        ReplicationSnapshotChunk chunk = PacketFactory<ReplicationSnapshotChunk>.Acquire().Value;
        chunk.SubscriptionId = subscriptionId;
        chunk.TableId = tableId;
        chunk.SnapshotLsn = snapshotLsn;
        chunk.RowCount = rowCount;
        chunk.RowsPayload = rowsPayload;
        chunk.IsEndOfStream = isEndOfStream;
        return chunk;
    }

    private static List<ChangeSetEntry> FILTER_ENTRIES(IReadOnlyList<ChangeSetEntry> entries, TableId tableId)
    {
        List<ChangeSetEntry> filtered = [];
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].TableId == tableId)
            {
                filtered.Add(entries[i]);
            }
        }

        return filtered;
    }

    private async Task SEND_CHANGE_SET_ASYNC(
        IConnection connection,
        LogSequenceNumber lsn,
        IReadOnlyList<ChangeSetEntry> entries,
        CancellationToken cancellationToken)
    {
        byte[] encoded = ChangeSetEncoder.Encode(entries);
        using PacketScope<ReplicationChangeSet> lease = PacketFactory<ReplicationChangeSet>.Acquire();
        ReplicationChangeSet packet = lease.Value;
        packet.CommittedLsn = lsn.Value;
        packet.EntryCount = (uint)entries.Count;
        packet.EntriesPayload = encoded;

        await _packetSender(connection, packet, cancellationToken).ConfigureAwait(false);
    }
}
