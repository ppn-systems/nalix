// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.Serialization;
using Nalix.Database.Contracts.Packets;

namespace Nalix.Database.Contracts.Tests.Packets;

public sealed class ReplicationPacketSerializationTests
{
    [Fact]
    public void LiteSerializer_RoundTripSnapshotAndChangeSet_PreservesPayloads()
    {
        ReplicationSnapshotChunk chunk = new()
        {
            TableId = 42U,
            SnapshotLsn = 999UL,
            RowCount = 2U,
            RowsPayload = new byte[] { 10, 20, 30, 40 },
            IsEndOfStream = true
        };

        byte[] chunkBytes = LiteSerializer.Serialize(chunk);
        ReplicationSnapshotChunk? decodedChunk = LiteSerializer.Deserialize<ReplicationSnapshotChunk>(chunkBytes, out int _);
        Assert.NotNull(decodedChunk);
        Assert.Equal(42U, decodedChunk.TableId);
        Assert.Equal(999UL, decodedChunk.SnapshotLsn);
        Assert.Equal(2U, decodedChunk.RowCount);
        Assert.Equal(new byte[] { 10, 20, 30, 40 }, decodedChunk.RowsPayload.ToArray());
        Assert.True(decodedChunk.IsEndOfStream);

        ReplicationChangeSet changeSet = new()
        {
            CommittedLsn = 1000UL,
            EntriesPayload = new byte[] { 5, 6, 7 }
        };

        byte[] changeBytes = LiteSerializer.Serialize(changeSet);
        ReplicationChangeSet? decodedSet = LiteSerializer.Deserialize<ReplicationChangeSet>(changeBytes, out int _);
        Assert.NotNull(decodedSet);
        Assert.Equal(1000UL, decodedSet.CommittedLsn);
        Assert.Equal(new byte[] { 5, 6, 7 }, decodedSet.EntriesPayload.ToArray());
    }
}
