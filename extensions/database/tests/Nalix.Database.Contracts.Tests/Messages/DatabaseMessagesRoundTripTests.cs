// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.Serialization;
using Nalix.Database.Contracts.Messages;

namespace Nalix.Database.Contracts.Tests.Messages;

public sealed class DatabaseMessagesRoundTripTests
{
    [Fact]
    public void LiteSerializer_AllDatabaseMessages_RoundTripAndResetCleanly()
    {
        CommandBatch cmd = new()
        {
            CommandName = "MovePlayer",
            ArgumentsPayload = new byte[] { 1, 2, 3 }
        };
        byte[] cmdBytes = LiteSerializer.Serialize(cmd);
        CommandBatch? cmdRoundTrip = LiteSerializer.Deserialize<CommandBatch>(cmdBytes, out int _);
        Assert.NotNull(cmdRoundTrip);
        Assert.Equal("MovePlayer", cmdRoundTrip.CommandName);
        Assert.Equal(new byte[] { 1, 2, 3 }, cmdRoundTrip.ArgumentsPayload.ToArray());
        cmdRoundTrip.ResetForPool();
        Assert.Equal(string.Empty, cmdRoundTrip.CommandName);
        Assert.True(cmdRoundTrip.ArgumentsPayload.IsEmpty);

        CommandComplete complete = new()
        {
            Succeeded = true,
            CommittedLsn = 42UL,
            ErrorMessage = string.Empty,
            ResultPayload = new byte[] { 9 }
        };
        CommandComplete? completeRoundTrip = LiteSerializer.Deserialize<CommandComplete>(LiteSerializer.Serialize(complete), out int _);
        Assert.NotNull(completeRoundTrip);
        Assert.True(completeRoundTrip.Succeeded);
        Assert.Equal(42UL, completeRoundTrip.CommittedLsn);
        Assert.Equal(new byte[] { 9 }, completeRoundTrip.ResultPayload.ToArray());
        completeRoundTrip.ResetForPool();
        Assert.False(completeRoundTrip.Succeeded);
        Assert.Equal(0UL, completeRoundTrip.CommittedLsn);

        ReplicationSubscribe sub = new() { SubscriptionId = 1U, TableId = 2U, ResumeFromLsn = 10UL };
        ReplicationSubscribe? subRoundTrip = LiteSerializer.Deserialize<ReplicationSubscribe>(LiteSerializer.Serialize(sub), out int _);
        Assert.NotNull(subRoundTrip);
        Assert.Equal(1U, subRoundTrip.SubscriptionId);
        Assert.Equal(2U, subRoundTrip.TableId);
        Assert.Equal(10UL, subRoundTrip.ResumeFromLsn);
        subRoundTrip.ResetForPool();
        Assert.Equal(0U, subRoundTrip.SubscriptionId);

        ReplicationUnsubscribe unsub = new() { SubscriptionId = 7U };
        ReplicationUnsubscribe? unsubRoundTrip = LiteSerializer.Deserialize<ReplicationUnsubscribe>(LiteSerializer.Serialize(unsub), out int _);
        Assert.NotNull(unsubRoundTrip);
        Assert.Equal(7U, unsubRoundTrip.SubscriptionId);
        unsubRoundTrip.ResetForPool();
        Assert.Equal(0U, unsubRoundTrip.SubscriptionId);

        ReplicationSnapshotChunk chunk = new()
        {
            SubscriptionId = 3U,
            TableId = 4U,
            SnapshotLsn = 55UL,
            RowCount = 1U,
            RowsPayload = new byte[] { 7, 8 },
            IsEndOfStream = true
        };
        ReplicationSnapshotChunk? chunkRoundTrip = LiteSerializer.Deserialize<ReplicationSnapshotChunk>(LiteSerializer.Serialize(chunk), out int _);
        Assert.NotNull(chunkRoundTrip);
        Assert.True(chunkRoundTrip.IsEndOfStream);
        Assert.Equal(55UL, chunkRoundTrip.SnapshotLsn);
        Assert.Equal(new byte[] { 7, 8 }, chunkRoundTrip.RowsPayload.ToArray());
        chunkRoundTrip.ResetForPool();
        Assert.False(chunkRoundTrip.IsEndOfStream);

        ReplicationChangeSet changeSet = new()
        {
            CommittedLsn = 77UL,
            EntryCount = 2U,
            EntriesPayload = new byte[] { 5, 6 }
        };
        ReplicationChangeSet? changeRoundTrip = LiteSerializer.Deserialize<ReplicationChangeSet>(LiteSerializer.Serialize(changeSet), out int _);
        Assert.NotNull(changeRoundTrip);
        Assert.Equal(77UL, changeRoundTrip.CommittedLsn);
        Assert.Equal(2U, changeRoundTrip.EntryCount);
        changeRoundTrip.ResetForPool();
        Assert.Equal(0UL, changeRoundTrip.CommittedLsn);
    }
}
