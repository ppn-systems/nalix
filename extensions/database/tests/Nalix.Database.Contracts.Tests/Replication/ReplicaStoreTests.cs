// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Serialization;
using Nalix.Database.Contracts.Packets;
using Nalix.Database.Contracts.Replication;
using Nalix.Environment.Memory;

namespace Nalix.Database.Contracts.Tests.Replication;

[Table("rep_players", IsPublic = true)]
public partial struct RepPlayer
{
    [Key]
    public ulong Id;
    public int Gold;
}

[Table("rep_items", IsPublic = true)]
public partial struct RepItem
{
    [Key]
    public ulong Id;
    public ulong OwnerId;
}

public sealed class ReplicaStoreTests
{
    [Fact]
    public void ApplyChangeSet_AcrossMultipleTables_CommitsAllBeforeInvokingCallbacks()
    {
        ReplicaStore store = new ReplicaStore()
            .RegisterTable<ulong, RepPlayer>()
            .RegisterTable<ulong, RepItem>();

        RepPlayer p1 = new() { Id = 1UL, Gold = 100 };
        RepItem item1 = new() { Id = 10UL, OwnerId = 1UL };

        int totalSize = ChangeBatchFormat.EntryHeaderSize + RepPlayer.GetSerializedSize(in p1) +
                        ChangeBatchFormat.EntryHeaderSize + RepItem.GetSerializedSize(in item1);
        byte[] payload = new byte[totalSize];
        DataWriter writer = new(payload);

        ChangeBatchFormat.WriteEntryHeader(ref writer, RepPlayer.Schema.Id, ChangeAction.Insert, RepPlayer.GetSerializedSize(in p1));
        RepPlayer.Write(ref writer, in p1);
        ChangeBatchFormat.WriteEntryHeader(ref writer, RepItem.Schema.Id, ChangeAction.Insert, RepItem.GetSerializedSize(in item1));
        RepItem.Write(ref writer, in item1);

        int callbackObservedItemCount = -1;
        store.Table<ulong, RepPlayer>().OnInsert += _ =>
            callbackObservedItemCount = store.Table<ulong, RepItem>().Count;

        store.ApplyChangeSet(new ReplicationChangeSet
        {
            CommittedLsn = 1UL,
            EntriesPayload = payload
        });

        Assert.Equal(1, callbackObservedItemCount);
        Assert.Equal(1UL, store.AppliedLsn.Value);
        Assert.True(store.Table<ulong, RepPlayer>().TryFindByKey(1UL, out RepPlayer storedPlayer));
        Assert.Equal(100, storedPlayer.Gold);
    }

    [Fact]
    public void ApplySnapshotChunk_WithMultipleChunks_AppliesAtomicallyAtEndOfStream()
    {
        ReplicaStore store = new ReplicaStore()
            .RegisterTable<ulong, RepPlayer>();

        RepPlayer p1 = new() { Id = 1UL, Gold = 50 };
        RepPlayer p2 = new() { Id = 2UL, Gold = 75 };

        byte[] chunk1Bytes = new byte[sizeof(int) + RepPlayer.GetSerializedSize(in p1)];
        DataWriter w1 = new(chunk1Bytes);
        ChangeBatchFormat.WriteSnapshotRowHeader(ref w1, RepPlayer.GetSerializedSize(in p1));
        RepPlayer.Write(ref w1, in p1);

        byte[] chunk2Bytes = new byte[sizeof(int) + RepPlayer.GetSerializedSize(in p2)];
        DataWriter w2 = new(chunk2Bytes);
        ChangeBatchFormat.WriteSnapshotRowHeader(ref w2, RepPlayer.GetSerializedSize(in p2));
        RepPlayer.Write(ref w2, in p2);

        store.ApplySnapshotChunk(new ReplicationSnapshotChunk
        {
            TableId = RepPlayer.Schema.Id.Value,
            SnapshotLsn = 5UL,
            RowCount = 1U,
            RowsPayload = chunk1Bytes,
            IsEndOfStream = false
        });
        Assert.Equal(0, store.Table<ulong, RepPlayer>().Count);

        store.ApplySnapshotChunk(new ReplicationSnapshotChunk
        {
            TableId = RepPlayer.Schema.Id.Value,
            SnapshotLsn = 5UL,
            RowCount = 1U,
            RowsPayload = chunk2Bytes,
            IsEndOfStream = true
        });

        Assert.Equal(2, store.Table<ulong, RepPlayer>().Count);
        Assert.Equal(5UL, store.AppliedLsn.Value);
    }

    [Fact]
    public void ReplicationCatchupBuffer_WhenCommitsRecorded_ReturnsMissedBatchesAfterLsn()
    {
        ReplicationCatchupBuffer buffer = new(maxCommits: 4);
        buffer.RecordCommit(new LogSequenceNumber(1UL), new byte[] { 1 });
        buffer.RecordCommit(new LogSequenceNumber(2UL), new byte[] { 2 });
        buffer.RecordCommit(new LogSequenceNumber(3UL), new byte[] { 3 });

        Assert.True(buffer.TryGetCommitsAfter(new LogSequenceNumber(1UL), out IReadOnlyList<ReplicationCatchupBuffer.BufferedCommit> missed));
        Assert.Equal(2, missed.Count);
        Assert.Equal(2UL, missed[0].Lsn.Value);
        Assert.Equal(3UL, missed[1].Lsn.Value);
    }
}
