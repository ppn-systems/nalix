// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Files;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests;

[Table("cold_audit_logs", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct ColdAuditLogRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index]
    public uint ActorId;

    [Index(IsOrdered = true)]
    public long TimestampMs;

    public string Message;
}

[Table("player_replays")]
public partial struct PlayerReplayRow
{
    [Key]
    public ulong MatchId;

    public BlobId ReplayBlob;

    public BlobId? OptionalThumbBlob;

    public string Title;
}

[Table("api_tokens")]
public partial struct ApiTokenRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public Bytes32 SecretHash;

    public Bytes32? SecondaryHash;

    public BlobId PolicyBlob;
}

[DatabaseContext]
public sealed partial class TieredAndFilesDbContext : DatabaseContext
{
    public DatabaseTable<ulong, ColdAuditLogRow> AuditLogs { get; }
    public DatabaseTable<ulong, PlayerReplayRow> Replays { get; }
    public DatabaseTable<ulong, ApiTokenRow> Tokens { get; }
}

public sealed class TieredAndFileStoreTests
{
    [Fact]
    public async Task TieredTable_EvictsColdPagesUnderBudget_FaultsInConcurrently_AndRecoversFromSnapshot()
    {
        using InMemoryStorageDevice device = new();

        using (TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b =>
        {
            _ = b.UseStorageDevice(device)
                .Configure(static opts =>
                {
                    opts.PageSlotCapacity = 64;
                    opts.TieredMemoryBudgetBytes = 8192L;
                    opts.MinResidentPagesPerTieredTable = 2;
                    opts.SyncMode = WalSyncMode.Buffered;
                });
        }))
        {
            _ = db.SaveChanges(static scope =>
            {
                for (int i = 1; i <= 600; i++)
                {
                    _ = scope.AuditLogs.Insert(new ColdAuditLogRow
                    {
                        ActorId = (uint)(i % 10),
                        TimestampMs = i * 1000L,
                        Message = $"audit_entry_{i}_payload"
                    });
                }
            });

            Assert.True(db.EvictedPageCount > 0);
            Assert.True(db.TieredResidentBytes <= 8192L);

            bool hasTierFile = false;
            IReadOnlyList<string> files = device.ListFiles();
            for (int i = 0; i < files.Count; i++)
            {
                if (files[i].StartsWith("tier_", StringComparison.Ordinal) && files[i].EndsWith(".pag", StringComparison.Ordinal))
                {
                    hasTierFile = true;
                    break;
                }
            }
            Assert.True(hasTierFile);

            // Multi-threaded concurrent reads across evicted cold pages
            Task[] readers = new Task[6];
            for (int t = 0; t < readers.Length; t++)
            {
                readers[t] = Task.Run(() =>
                {
                    db.Read(static scope =>
                    {
                        Assert.True(scope.AuditLogs.TryFindByKey(1UL, out ColdAuditLogRow first));
                        Assert.Equal("audit_entry_1_payload", first.Message);

                        Assert.True(scope.AuditLogs.TryFindByKey(320UL, out ColdAuditLogRow mid));
                        Assert.Equal("audit_entry_320_payload", mid.Message);

                        int rangeCount = scope.AuditLogs
                            .WhereRange(ColdAuditLogRow.IndexByTimestampMs, 10_000L, 50_000L)
                            .Count();
                        Assert.Equal(41, rangeCount);
                    });
                });
            }

            await Task.WhenAll(readers);

            // Evict again, then update an evicted row and verify persistence + snapshot
            _ = db.EvictColdPages(0L);
            Assert.True(db.EvictedPageCount > 0);

            _ = db.SaveChanges(static scope =>
            {
                Assert.True(scope.AuditLogs.TryFindByKey(5UL, out ColdAuditLogRow row5));
                row5.Message = "mutated_after_evict";
                Assert.True(scope.AuditLogs.Update(in row5));
            });

            _ = db.CreateSnapshot(pruneWalSegments: true);
        }

        // Reopen and verify swap files were purged cleanly and budget enforced during recovery
        using (TieredAndFilesDbContext reopened = TieredAndFilesDbContext.Create(b =>
        {
            _ = b.UseStorageDevice(device)
                .Configure(static opts =>
                {
                    opts.PageSlotCapacity = 64;
                    opts.TieredMemoryBudgetBytes = 8192L;
                    opts.MinResidentPagesPerTieredTable = 2;
                });
        }))
        {
            Assert.Equal(600, reopened.AuditLogs.Count);
            Assert.True(reopened.EvictedPageCount > 0);
            Assert.True(reopened.TieredResidentBytes <= 8192L);
            Assert.True(reopened.AuditLogs.TryFind(5UL, out ColdAuditLogRow row5));
            Assert.Equal("mutated_after_evict", row5.Message);

            // Corrupt a swap file and confirm fault-in throws DatabaseCorruptionException
            _ = reopened.EvictColdPages(0L);
            string? tierFile = null;
            IReadOnlyList<string> filesAfter = device.ListFiles();
            for (int i = 0; i < filesAfter.Count; i++)
            {
                if (filesAfter[i].StartsWith("tier_", StringComparison.Ordinal) && filesAfter[i].EndsWith(".pag", StringComparison.Ordinal))
                {
                    tierFile = filesAfter[i];
                    break;
                }
            }

            Assert.NotNull(tierFile);
            device.CorruptFileByte(tierFile!, offset: 16L);

            _ = Assert.Throws<DatabaseCorruptionException>(() =>
            {
                reopened.Read(static scope =>
                {
                    foreach (ColdAuditLogRow _ in scope.AuditLogs.AsQuery())
                    {
                    }
                });
            });
        }
    }

    [Fact]
    public void FileStore_Deduplicates_StreamsChunks_ReadsRanges_AndReclaimsOrphans()
    {
        using InMemoryStorageDevice device = new();
        using TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device));

        byte[] payload = new byte[150_000];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31) & 0xFF);
        }

        // Streaming upload + deduplication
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

        // Full BufferLease read + cross-chunk ReadRange
        using (BufferLease lease = db.Files.ReadLease(id1))
        {
            Assert.Equal(payload.Length, lease.Length);
            Assert.True(lease.Span.SequenceEqual(payload));
        }

        byte[] slice = new byte[20_000];
        int readSlice = db.Files.ReadRange(id1, offset: 60_000L, slice);
        Assert.Equal(20_000, readSlice);
        Assert.True(slice.AsSpan().SequenceEqual(payload.AsSpan(60_000, 20_000)));

        // Re-entrant Put inside SaveChanges + orphan reclamation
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

        // Remove Match 200 so inline.replay becomes unreferenced; orphan.txt was never referenced
        Assert.True(db.Replays.Remove(200UL));
        int reclaimed = db.Files.ReclaimOrphanedFiles();
        Assert.Equal(2, reclaimed);
        Assert.Equal(2, db.Files.Count);
        Assert.False(db.Files.Exists(orphanId));
        Assert.True(db.Files.Exists(id1));
        Assert.True(db.Files.Exists(thumbId));

        // Corruption detection on blob file
        string blobFileName = $"blob_{id1.ToHexString()}.bin";
        device.CorruptFileByte(blobFileName, offset: 30L);
        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            using BufferLease _ = db.Files.ReadLease(id1);
        });
    }

    [Fact]
    public void Bytes32Columns_SupportUniqueIndexSnapshotWalRecovery_AndDoNotAffectBlobGc()
    {
        using InMemoryStorageDevice device = new();

        byte[] hashBytes1 = new byte[Bytes32.Size];
        byte[] hashBytes2 = new byte[Bytes32.Size];
        for (int i = 0; i < Bytes32.Size; i++)
        {
            hashBytes1[i] = (byte)(i + 10);
            hashBytes2[i] = (byte)(250 - i);
        }

        Bytes32 hash1 = new(hashBytes1);
        Bytes32 hash2 = new(hashBytes2);
        BlobId policyBlobId;

        using (TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device)))
        {
            policyBlobId = db.Files.Put("policy-v1"u8, "policy.json", compress: false);

            _ = db.Tokens.Add(new ApiTokenRow
            {
                SecretHash = hash1,
                SecondaryHash = hash2,
                PolicyBlob = policyBlobId
            });

            _ = db.CreateSnapshot(pruneWalSegments: true);

            _ = db.Tokens.Add(new ApiTokenRow
            {
                SecretHash = hash2,
                SecondaryHash = null,
                PolicyBlob = BlobId.Empty
            });

            // Put an unreferenced blob whose SHA-256 won't be confused with Bytes32 columns
            _ = db.Files.Put("unused-blob"u8, "unused.bin", compress: false);
            int reclaimed = db.Files.ReclaimOrphanedFiles();
            Assert.Equal(1, reclaimed);
            Assert.True(db.Files.Exists(policyBlobId));
        }

        using (TieredAndFilesDbContext reopened = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device)))
        {
            Assert.Equal(2, reopened.Tokens.Count);
            Assert.True(reopened.Tokens.TryFindByIndex(ApiTokenRow.IndexBySecretHash, hash1, out ApiTokenRow row1));
            Assert.Equal(hash1, row1.SecretHash);
            Assert.Equal(hash2, row1.SecondaryHash);
            Assert.Equal(policyBlobId, row1.PolicyBlob);

            Assert.True(reopened.Tokens.TryFindByIndex(ApiTokenRow.IndexBySecretHash, hash2, out ApiTokenRow row2));
            Assert.Equal(hash2, row2.SecretHash);
            Assert.Null(row2.SecondaryHash);
            Assert.True(row2.PolicyBlob.IsEmpty);
        }
    }
}
