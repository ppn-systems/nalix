// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Contracts.Messages;
using Nalix.Database.Contracts.Replication;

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
        byte[] p1Wire = new byte[RepPlayer.GetWireByteCount(p1)];
        _ = RepPlayer.SerializeWire(p1, p1Wire);

        store.ApplySnapshotChunk(new ReplicationSnapshotChunk
        {
            SubscriptionId = 1U,
            TableId = RepPlayer.Schema.Id.Value,
            SnapshotLsn = 1UL,
            RowCount = 1U,
            RowsPayload = ChangeSetEncoder.EncodeSnapshotRows(
                [new ChangeSetEntry(RepPlayer.Schema.Id, ReplicationAction.Insert, p1Wire)],
                0,
                1),
            IsEndOfStream = true
        });

        Assert.Equal(1UL, store.AppliedLsn.Value);

        bool observedUpdatedGoldDuringItemInsert = false;
        store.Table<ulong, RepItem>().OnInsert += _ =>
        {
            // Phase 3 guarantees RepPlayer is already updated before RepItem.OnInsert fires!
            observedUpdatedGoldDuringItemInsert =
                store.Table<ulong, RepPlayer>().TryFindByKey(1UL, out RepPlayer updated) &&
                updated.Gold == 50;
        };

        RepPlayer p1Updated = new() { Id = 1UL, Gold = 50 };
        byte[] p1UpdWire = new byte[RepPlayer.GetWireByteCount(p1Updated)];
        _ = RepPlayer.SerializeWire(p1Updated, p1UpdWire);

        RepItem newItem = new() { Id = 10UL, OwnerId = 1UL };
        byte[] itemWire = new byte[RepItem.GetWireByteCount(newItem)];
        _ = RepItem.SerializeWire(newItem, itemWire);

        byte[] encoded = ChangeSetEncoder.Encode(
        [
            new ChangeSetEntry(RepPlayer.Schema.Id, ReplicationAction.Update, p1UpdWire),
            new ChangeSetEntry(RepItem.Schema.Id, ReplicationAction.Insert, itemWire)
        ]);

        ReplicationChangeSet changeSet = new()
        {
            CommittedLsn = 2UL,
            EntryCount = 2U,
            EntriesPayload = encoded
        };

        store.ApplyChangeSet(changeSet);
        Assert.True(observedUpdatedGoldDuringItemInsert);
        Assert.Equal(2UL, store.AppliedLsn.Value);

        // Duplicate/older LSN is idempotently ignored.
        int insertCalls = 0;
        store.Table<ulong, RepItem>().OnInsert += _ => insertCalls++;
        store.ApplyChangeSet(changeSet);
        Assert.Equal(0, insertCalls);
    }
}
