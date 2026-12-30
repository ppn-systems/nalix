// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Files;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests.Files;

public sealed class DatabaseFileStoreTests
{
    [Fact]
    public void Put_WithChunkedAndDuplicateBlobs_ReadsRangesAndReclaimsOrphans()
    {
        using InMemoryStorageDevice device = new();
        using TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device));

        byte[] payload = new byte[150_000];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31) & 0xFF);
        }

        BlobId id1;
        using (DatabaseFileSpool spool = db.Files.BeginUpload("match_1.replay", compress: true))
        {
            spool.Write(payload.AsSpan(0, 70_000));
            spool.Write(payload.AsSpan(70_000));
            id1 = spool.Commit();
        }

        BlobId id2 = db.Files.Put(payload, "match_1_duplicate.replay", compress: true);
        Assert.Equal(id1, id2);
        Assert.Equal(1, db.Files.Count);
        Assert.True(db.Files.Exists(id1));
        Assert.True(db.Files.TryGetInfo(id1, out StoredFileRow info));
        Assert.Equal(150_000L, info.SizeBytes);

        using (BufferLease lease = db.Files.ReadLease(id1))
        {
            Assert.Equal(payload.Length, lease.Length);
            Assert.True(lease.Span.SequenceEqual(payload));
        }

        byte[] slice = new byte[20_000];
        int readSlice = db.Files.ReadRange(id1, offset: 60_000L, slice);
        Assert.Equal(20_000, readSlice);
        Assert.True(slice.AsSpan().SequenceEqual(payload.AsSpan(60_000, 20_000)));

        BlobId orphanId = db.Files.Put("orphan_data"u8, "orphan.txt", compress: false);
        BlobId thumbId = db.Files.Put("thumb_png"u8, "thumb.png", compress: false);

        _ = db.SaveChanges((db, id1, thumbId), static (scope, s) =>
        {
            BlobId extraInline = s.db.Files.Put("inline_replay"u8, "inline.replay", compress: false);
            _ = scope.Replays.Insert(new PlayerReplayRow
            {
                MatchId = 100UL,
                ReplayBlob = s.id1,
                OptionalThumbBlob = s.thumbId,
                Title = "Finals"
            });
            _ = scope.Replays.Insert(new PlayerReplayRow
            {
                MatchId = 200UL,
                ReplayBlob = extraInline,
                OptionalThumbBlob = null,
                Title = "SemiFinals"
            });
        });

        Assert.Equal(4, db.Files.Count);

        Assert.True(db.Replays.Remove(200UL));
        int reclaimed = db.Files.ReclaimOrphanedFiles();
        Assert.Equal(2, reclaimed);
        Assert.Equal(2, db.Files.Count);
        Assert.False(db.Files.Exists(orphanId));
        Assert.True(db.Files.Exists(id1));
        Assert.True(db.Files.Exists(thumbId));

        string blobFileName = $"blob_{id1.ToHexString()}.bin";
        device.CorruptFileByte(blobFileName, offset: 30L);
        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            using BufferLease _ = db.Files.ReadLease(id1);
        });
    }

    [Fact]
    public void Put_AfterRolledBackTransactionAndCompressedReupload_PreservesMetadataAndPayload()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<RegParentRow>()
            .Build();

        byte[] payload = new byte[512];
        Array.Fill(payload, (byte)'Z');

        _ = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteTransaction((db, payload), static (tx, s) =>
            {
                _ = s.db.Files.Put(s.payload, "uncompressed_aborted.bin", compress: false);
                throw new InvalidOperationException("Abort after Put");
            }));

        Assert.Equal(0, db.Files.Count);

        BlobId id = db.Files.Put(payload, "compressed_committed.bin", compress: true);
        Assert.Equal(1, db.Files.Count);
        Assert.True(db.Files.TryGetInfo(id, out StoredFileRow info));
        Assert.True(info.IsCompressed);

        using BufferLease lease = db.Files.ReadLease(id);
        Assert.True(lease.Span.SequenceEqual(payload));
    }
}
