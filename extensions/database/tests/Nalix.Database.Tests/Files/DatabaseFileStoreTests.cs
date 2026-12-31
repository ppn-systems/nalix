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

    [Fact]
    public void Dispose_WhenSpoolIsNotCommitted_DeletesTemporarySpoolFile()
    {
        using InMemoryStorageDevice device = new();
        using TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device));

        using (DatabaseFileSpool spool = db.Files.BeginUpload("aborted.bin", compress: true))
        {
            spool.Write("partial-bytes"u8);
        }

        IReadOnlyList<string> files = device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            Assert.False(files[i].StartsWith("spool_", StringComparison.Ordinal));
        }

        Assert.Equal(0, db.Files.Count);
    }

    [Fact]
    public void Put_WithEmptyBlobMixedCompressionDeleteAndEdgeReads_MaintainsConsistentMetadata()
    {
        using InMemoryStorageDevice device = new();
        using TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device));

        BlobId emptyId = db.Files.Put(ReadOnlySpan<byte>.Empty, "empty.bin", compress: true);
        Assert.True(db.Files.TryGetInfo(emptyId, out StoredFileRow emptyInfo));
        Assert.Equal(0L, emptyInfo.SizeBytes);

        using (BufferLease emptyLease = db.Files.ReadLease(emptyId))
        {
            Assert.Equal(0, emptyLease.Length);
        }

        byte[] data = new byte[256];
        Array.Fill(data, (byte)0x7E);
        BlobId id = db.Files.Put(data, "raw.bin", compress: false);
        BlobId dupId = db.Files.Put(data, "dup_with_compress_flag.bin", compress: true);
        Assert.Equal(id, dupId);
        Assert.True(db.Files.TryGetInfo(id, out StoredFileRow info));
        Assert.False(info.IsCompressed);

        byte[] tooSmall = new byte[10];
        _ = Assert.Throws<ArgumentException>(() => _ = db.Files.Read(id, tooSmall));
        _ = Assert.Throws<FileNotFoundException>(() => _ = db.Files.ReadLease(BlobId.Empty));
        _ = Assert.Throws<FileNotFoundException>(() => _ = db.Files.ReadRange(BlobId.Empty, 0L, tooSmall));

        Assert.True(db.Files.Delete(id));
        Assert.False(db.Files.Exists(id));
        Assert.False(db.Files.Delete(BlobId.Empty));
    }

    [Fact]
    public void Put_AcrossWalAndSnapshotRestart_RecoversStoredFileCatalogAndPayloads()
    {
        using InMemoryStorageDevice device = new();
        BlobId blobId;
        byte[] payload = "persistent-blob-across-restart"u8.ToArray();

        using (TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device)))
        {
            blobId = db.Files.Put(payload, "restart.bin", compress: false);
            _ = db.Replays.Add(new PlayerReplayRow
            {
                MatchId = 1UL,
                ReplayBlob = blobId,
                Title = "Saved"
            });
            _ = db.CreateSnapshot(pruneWalSegments: true);
        }

        using (TieredAndFilesDbContext reopened = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device)))
        {
            Assert.True(reopened.Files.Exists(blobId));
            byte[] readBack = new byte[payload.Length];
            int copied = reopened.Files.Read(blobId, readBack);
            Assert.Equal(payload.Length, copied);
            Assert.Equal(payload, readBack);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReclaimOrphanedFiles_WhileUploadIsOpen_KeepsActiveSpoolAndRemovesStaleOnes(bool useDirectory)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_reclaim_spool_{Guid.NewGuid():N}");
        using InMemoryStorageDevice memory = new();
        try
        {
            DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder().RegisterTable<RegParentRow>();
            builder = useDirectory ? builder.UseDirectory(dir) : builder.UseStorageDevice(memory);
            using DatabaseDataSource db = builder.Build();

            const string staleSpool = "spool_00000000DEADBEEF.tmp";
            if (useDirectory)
            {
                File.WriteAllBytes(Path.Combine(dir, staleSpool), [1, 2, 3]);
            }
            else
            {
                using Nalix.Database.Abstractions.Storage.IStorageFile stale = memory.OpenFile(staleSpool, writable: true);
                stale.WriteAt(0L, [1, 2, 3]);
            }

            byte[] payload = new byte[2000];
            Array.Fill(payload, (byte)'Q');
            BlobId id;
            using (DatabaseFileSpool spool = db.Files.BeginUpload("in-flight.bin"))
            {
                spool.Write(payload.AsSpan(0, 1000));
                Assert.Equal(1, db.Files.ReclaimOrphanedFiles());
                spool.Write(payload.AsSpan(1000));
                id = spool.Commit();
            }

            Assert.True(db.Files.Exists(id));
            using BufferLease lease = db.Files.ReadLease(id);
            Assert.True(lease.Span.SequenceEqual(payload));
            Assert.False(useDirectory
                ? File.Exists(Path.Combine(dir, staleSpool))
                : memory.FileExists(staleSpool));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
