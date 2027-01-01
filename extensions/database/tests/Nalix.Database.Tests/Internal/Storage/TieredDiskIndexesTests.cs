// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Storage;

[Table("stage3_items", EvictionPolicy = TableEvictionPolicy.Tiered)]
[Index(nameof(Group), nameof(Seq), IsOrdered = true)]
public partial struct Stage3ItemRow
{
    [Key]
    public Guid Id { get; set; }

    [Index(IsUnique = true)]
    public string? UniqueCode { get; set; }

    [Index]
    public string? Tag { get; set; }

    [Index(IsOrdered = true)]
    public long Score { get; set; }

    public long Group { get; set; }

    public long Seq { get; set; }

    public byte[] Payload { get; set; }
}

[Table("stage3_parents", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct Stage3ParentRow
{
    [Key]
    public ulong Id { get; set; }

    public string Name { get; set; }
}

[Table("stage3_children", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct Stage3ChildRow
{
    [Key]
    public ulong Id { get; set; }

    [Index]
    [ForeignKey(typeof(Stage3ParentRow), OnDelete = ReferentialAction.Cascade)]
    public ulong ParentId { get; set; }

    public string Label { get; set; }
}

public sealed class TieredDiskIndexesTests
{
    [Fact]
    public void Open_WhenVerifyTieredPagesOnOpenIsFalse_LoadsOnlyDirectoriesAndDefersBlockReads()
    {
        using InMemoryStorageDevice inner = new();
        List<Guid> ids = [];

        using (DatabaseDataSource seed = OpenItems(inner, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            SeedItems(seed, ids, count: 500);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        string snapName = SingleSnapshotFile(inner);
        long snapshotLength;
        using (IStorageFile snapFile = inner.OpenFile(snapName, writable: false))
        {
            snapshotLength = snapFile.Length;
        }

        using CountingStorageDevice counting = new(inner);
        using DatabaseDataSource reopened = OpenItems(counting, budgetBytes: 65_536L, verifyOnOpen: false);

        // Only the stream directory was read — page blocks and index leaf blocks were NOT read.
        Assert.True(counting.BytesRead < snapshotLength / 4L, $"Expected lazy open to read < 25% of snapshot ({snapshotLength} B), read {counting.BytesRead} B.");
        Assert.Equal(0L, counting.SwapBytesWritten);
        Assert.True(reopened.EvictedPageCount > 0);
        Assert.Equal(0L, reopened.TieredResidentBytes);
        long directoryOnlyIndexBytes = reopened.IndexResidentBytes;
        Assert.Equal(500, reopened.Read(static snap => snap.Count<Guid, Stage3ItemRow>()));

        // Point lookup faults only the needed index leaf and data page.
        Guid targetId = ids[250];
        reopened.Read(snap =>
        {
            Assert.True(snap.TryFindByKey<Guid, Stage3ItemRow>(targetId, out Stage3ItemRow row));
            Assert.Equal("code_0250", row.UniqueCode);
            Assert.Equal(250L, row.Score);
        });

        long residentAfterLookup = reopened.TieredResidentBytes;
        Assert.True(reopened.IndexResidentBytes > directoryOnlyIndexBytes);

        // EvictColdPages(0) drops cached index leaf blocks back to directory-only while keeping MinResidentPagesPerTieredTable = 1 data page.
        _ = reopened.EvictColdPages(0L);
        Assert.True(reopened.TieredResidentBytes < residentAfterLookup);
        Assert.Equal(directoryOnlyIndexBytes, reopened.IndexResidentBytes);
    }

    [Fact]
    public void Open_WhenPageBlockDamaged_VerifyOnOpenTrueThrowsAtOpenAndFalseThrowsOnFirstAccessAndVerify()
    {
        using InMemoryStorageDevice device = new();
        List<Guid> ids = [];

        using (DatabaseDataSource seed = OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            SeedItems(seed, ids, count: 300);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        // Flip a byte inside page 0's payload block (past 24B snapshot header + 12B frame header + 28B page record header).
        string snapName = SingleSnapshotFile(device);
        device.CorruptFileByte(snapName, offset: 80L);

        // Default (VerifyTieredPagesOnOpen = true) refuses the damaged snapshot at open.
        _ = Assert.Throws<DatabasePageDamagedException>(() => OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: true));

        // Deferred verification opens cleanly and catches corruption on first access or explicit VerifyTieredIntegrity().
        using DatabaseDataSource lazy = OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: false);

        // Reading a row on an intact later page succeeds.
        Guid intactId = ids[250];
        lazy.Read(snap => Assert.True(snap.TryFindByKey<Guid, Stage3ItemRow>(intactId, out _)));

        // Reading a row on damaged page 0 throws DatabaseCorruptionException.
        Guid damagedId = ids[0];
        _ = Assert.Throws<DatabasePageDamagedException>(() =>
            lazy.Read(snap => _ = snap.TryFindByKey<Guid, Stage3ItemRow>(damagedId, out _)));

        // Explicit integrity check also catches the damaged page.
        _ = Assert.Throws<DatabasePageDamagedException>(() => lazy.VerifyTieredIntegrity());
    }

    [Fact]
    public void Open_WhenDiskIndexLeafDamaged_VerifyOnOpenTrueThrowsAtOpenAndFalseThrowsOnLookupAndVerify()
    {
        using InMemoryStorageDevice device = new();
        List<Guid> ids = [];

        using (DatabaseDataSource seed = OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            SeedItems(seed, ids, count: 200);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        // Flip a byte inside a disk index leaf block (the last block frames sit right before the final directory chunk).
        string snapName = SingleSnapshotFile(device);
        long indexBlockOffset = FindLastIndexBlockPayloadOffset(device, snapName);
        Assert.True(indexBlockOffset > 0L);
        device.CorruptFileByte(snapName, offset: indexBlockOffset + 10L);

        _ = Assert.Throws<DatabasePageDamagedException>(() => OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: true));

        using DatabaseDataSource lazy = OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: false);
        _ = Assert.Throws<DatabasePageDamagedException>(() => lazy.VerifyTieredIntegrity());
    }

    [Fact]
    public void DiskIndexOverlay_WhenInsertUpdateDeleteAndReinsertOccur_PreservesExactPointRangeTopAndUniqueSemantics()
    {
        using InMemoryStorageDevice device = new();
        List<Guid> ids = [];

        using (DatabaseDataSource seed = OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            SeedItems(seed, ids, count: 400);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        using (DatabaseDataSource db = OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: false))
        {
            // 1. Unique constraints against on-disk entries.
            _ = Assert.Throws<DuplicateKeyException>(() => db.ExecuteTransaction(tx =>
                _ = tx.Table<Guid, Stage3ItemRow>().Insert(new Stage3ItemRow
                {
                    Id = ids[10],
                    UniqueCode = "fresh_unique",
                    Tag = "tag_0",
                    Score = 9999L,
                    Group = 1L,
                    Seq = 1L,
                    Payload = [1, 2, 3],
                })));

            _ = Assert.Throws<DuplicateKeyException>(() => db.ExecuteTransaction(tx =>
                _ = tx.Table<Guid, Stage3ItemRow>().Insert(new Stage3ItemRow
                {
                    Id = Guid.NewGuid(),
                    UniqueCode = "code_0010",
                    Tag = "tag_0",
                    Score = 9999L,
                    Group = 1L,
                    Seq = 1L,
                    Payload = [1, 2, 3],
                })));

            // 2. Delete a disk row, verify gone, re-insert same primary key and unique code, then delete again.
            Guid reuseId = ids[20];
            _ = db.ExecuteTransaction(tx => Assert.True(tx.Table<Guid, Stage3ItemRow>().Delete(reuseId)));
            Assert.Equal(399, db.Read(static snap => snap.Count<Guid, Stage3ItemRow>()));
            db.Read(snap =>
            {
                ReadTableSet<Guid, Stage3ItemRow> items = snap.Table<Guid, Stage3ItemRow>();
                Assert.False(items.TryFindByKey(reuseId, out _));
                Assert.False(items.TryFindByUniqueIndex(Stage3ItemRow.IndexByUniqueCode, "code_0020", out _));
            });

            _ = db.ExecuteTransaction(tx => _ = tx.Table<Guid, Stage3ItemRow>().Insert(new Stage3ItemRow
            {
                Id = reuseId,
                UniqueCode = "code_0020",
                Tag = "reused_tag",
                Score = 2000L,
                Group = 9L,
                Seq = 999L,
                Payload = [9, 8, 7],
            }));
            Assert.Equal(400, db.Read(static snap => snap.Count<Guid, Stage3ItemRow>()));

            // 3. Update a disk row's indexed columns K1 -> K2 -> K1 (must appear exactly once, never duplicated).
            Guid updateId = ids[30];
            _ = db.ExecuteTransaction(tx =>
            {
                TableSet<Guid, Stage3ItemRow> table = tx.Table<Guid, Stage3ItemRow>();
                Assert.True(table.TryFindByKey(updateId, out Stage3ItemRow row));
                row.UniqueCode = "code_0030_v2";
                row.Tag = "tag_temp";
                row.Score = 5000L;
                Assert.True(table.Update(in row));
            });

            _ = db.ExecuteTransaction(tx =>
            {
                TableSet<Guid, Stage3ItemRow> table = tx.Table<Guid, Stage3ItemRow>();
                Assert.True(table.TryFindByKey(updateId, out Stage3ItemRow row));
                row.UniqueCode = "code_0030";
                row.Tag = "tag_0";
                row.Score = 30L;
                Assert.True(table.Update(in row));
            });

            db.Read(snap =>
            {
                ReadTableSet<Guid, Stage3ItemRow> items = snap.Table<Guid, Stage3ItemRow>();
                int score30Count = items.WhereRange(Stage3ItemRow.IndexByScore, 30L, 30L).Count();
                Assert.Equal(1, score30Count);
                Assert.False(items.TryFindByUniqueIndex(Stage3ItemRow.IndexByUniqueCode, "code_0030_v2", out _));
                Assert.True(items.TryFindByUniqueIndex(Stage3ItemRow.IndexByUniqueCode, "code_0030", out Stage3ItemRow restored));
                Assert.Equal(updateId, restored.Id);
            });

            // 4. Insert a new overlay row with null Tag + high score and verify sorted range & Top-K merge across disk + overlay.
            Guid overlayHighId = Guid.NewGuid();
            _ = db.ExecuteTransaction(tx => _ = tx.Table<Guid, Stage3ItemRow>().Insert(new Stage3ItemRow
            {
                Id = overlayHighId,
                UniqueCode = null,
                Tag = null,
                Score = 10_000L,
                Group = 2L,
                Seq = 500L,
                Payload = [42],
            }));

            db.Read(snap =>
            {
                ReadTableSet<Guid, Stage3ItemRow> items = snap.Table<Guid, Stage3ItemRow>();

                // Sorted range across disk (15..25) + overlay (2000 excluded, 30 excluded):
                long prevScore = long.MinValue;
                int count = 0;
                foreach (Stage3ItemRow row in items.WhereRange(Stage3ItemRow.IndexByScore, 15L, 25L))
                {
                    Assert.True(row.Score >= prevScore);
                    prevScore = row.Score;
                    count++;
                }

                // Scores 15..25 minus deleted score 20 = 10 rows.
                Assert.Equal(10, count);

                // Top-3 descending: overlayHighId (10000), reuseId (2000), disk max (399).
                Stage3ItemRow[] topDesc = new Stage3ItemRow[3];
                int topCount = items.QueryTop(Stage3ItemRow.IndexByScore, topDesc, descending: true);
                Assert.Equal(3, topCount);
                Assert.Equal(10_000L, topDesc[0].Score);
                Assert.Equal(2000L, topDesc[1].Score);
                Assert.Equal(399L, topDesc[2].Score);

                // Composite ordered index lookup spanning disk + overlay for Group = 2.
                int group2Count = items.WhereRange(Stage3ItemRow.IndexByGroupAndSeq, (2L, 0L), (2L, 1000L)).Count();
                Assert.True(group2Count > 1);

                // Null unique & non-unique hash index lookups.
                Assert.True(items.TryFindByUniqueIndex(Stage3ItemRow.IndexByUniqueCode, null!, out Stage3ItemRow nullUnique));
                Assert.Equal(overlayHighId, nullUnique.Id);
                Assert.Equal(1, items.WhereIndex(Stage3ItemRow.IndexByTag, null!).Count());
            });

            // 5. Rollback over disk-backed rows restores exact disk visibility.
            Guid rollbackId = ids[50];
            _ = Assert.Throws<InvalidOperationException>(() => db.ExecuteTransaction(tx =>
            {
                TableSet<Guid, Stage3ItemRow> table = tx.Table<Guid, Stage3ItemRow>();
                Assert.True(table.Delete(rollbackId));
                throw new InvalidOperationException("Force rollback");
            }));

            db.Read(snap =>
            {
                Assert.True(snap.TryFindByKey<Guid, Stage3ItemRow>(rollbackId, out Stage3ItemRow r));
                Assert.Equal("code_0050", r.UniqueCode);
            });

            // 6. Checkpoint merges overlay + tombstones into a new snapshot, and a second unchanged checkpoint exercises fast-copy.
            _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
            _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        // Reopen from the merged snapshot and verify everything persisted cleanly.
        using DatabaseDataSource merged = OpenItems(device, budgetBytes: 65_536L, verifyOnOpen: true);
        Assert.Equal(401, merged.Read(static snap => snap.Count<Guid, Stage3ItemRow>()));
        merged.Read(snap =>
        {
            ReadTableSet<Guid, Stage3ItemRow> items = snap.Table<Guid, Stage3ItemRow>();
            Assert.True(items.TryFindByUniqueIndex(Stage3ItemRow.IndexByUniqueCode, "code_0020", out Stage3ItemRow reused));
            Assert.Equal(2000L, reused.Score);
            Assert.True(items.TryFindByUniqueIndex(Stage3ItemRow.IndexByUniqueCode, null!, out Stage3ItemRow nullRow));
            Assert.Equal(10_000L, nullRow.Score);
            Assert.Equal(1, items.WhereIndex(Stage3ItemRow.IndexByTag, null!).Count());
        });
    }

    [Fact]
    public void ForeignKeys_WhenTieredTablesUseDiskIndexes_EnforceCascadeDelete()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource seed = OpenForeignKeyDb(device, verifyOnOpen: true))
        {
            _ = seed.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, Stage3ParentRow> parents = tx.Table<ulong, Stage3ParentRow>();
                TableSet<ulong, Stage3ChildRow> children = tx.Table<ulong, Stage3ChildRow>();
                for (ulong p = 1UL; p <= 50UL; p++)
                {
                    _ = parents.Insert(new Stage3ParentRow { Id = p, Name = $"parent_{p}" });
                    for (ulong c = 0UL; c < 4UL; c++)
                    {
                        _ = children.Insert(new Stage3ChildRow
                        {
                            Id = (p * 10UL) + c,
                            ParentId = p,
                            Label = $"child_{p}_{c}",
                        });
                    }
                }
            });

            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        using DatabaseDataSource reopened = OpenForeignKeyDb(device, verifyOnOpen: false);
        _ = reopened.ExecuteTransaction(static tx => Assert.True(tx.Table<ulong, Stage3ParentRow>().Delete(10UL)));

        reopened.Read(static snap =>
        {
            Assert.Equal(49, snap.Count<ulong, Stage3ParentRow>());
            Assert.Equal(196, snap.Count<ulong, Stage3ChildRow>());
            Assert.Equal(0, snap.Table<ulong, Stage3ChildRow>().WhereIndex(Stage3ChildRow.IndexByParentId, 10UL).Count());
        });
    }

    [Fact]
    public void DiskIndexes_WhenEncryptedAndKeyRotated_ReopenLookupAndVerifyWork()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_stage3_enc_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key1 = CreateKey(0x41);
            Bytes32 key2 = CreateKey(0x73);
            List<Guid> ids = [];

            using (DatabaseDataSource seed = OpenItemsDir(dir, key1, verifyOnOpen: true))
            {
                SeedItems(seed, ids, count: 350);
                _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
            }

            using (DatabaseDataSource reopened = OpenItemsDir(dir, key1, verifyOnOpen: false))
            {
                reopened.VerifyTieredIntegrity();
                reopened.RotateEncryptionKey(key2, reencryptFiles: true);
                _ = reopened.EvictColdPages(0L);

                Guid target = ids[175];
                reopened.Read(snap =>
                {
                    Assert.True(snap.TryFindByKey<Guid, Stage3ItemRow>(target, out Stage3ItemRow row));
                    Assert.Equal("code_0175", row.UniqueCode);
                });
            }

            using DatabaseDataSource withNewKey = OpenItemsDir(dir, key2, verifyOnOpen: true);
            Assert.Equal(350, withNewKey.Read(static snap => snap.Count<Guid, Stage3ItemRow>()));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private static DatabaseDataSource OpenItems(IStorageDevice device, long budgetBytes, bool verifyOnOpen)
        => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = budgetBytes;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.VerifyTieredPagesOnOpen = verifyOnOpen;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<Guid, Stage3ItemRow>()
            .Build();

    private static DatabaseDataSource OpenItemsDir(string dir, Bytes32 key, bool verifyOnOpen)
        => new DatabaseDataSourceBuilder()
            .UseDirectory(dir)
            .UseEncryption(key)
            .Configure(opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = 65_536L;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.VerifyTieredPagesOnOpen = verifyOnOpen;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<Guid, Stage3ItemRow>()
            .Build();

    private static DatabaseDataSource OpenForeignKeyDb(IStorageDevice device, bool verifyOnOpen)
        => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = 32_768L;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.VerifyTieredPagesOnOpen = verifyOnOpen;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<ulong, Stage3ParentRow>()
            .RegisterTable<ulong, Stage3ChildRow>()
            .Build();

    private static void SeedItems(DatabaseDataSource db, List<Guid> ids, int count)
    {
        _ = db.ExecuteTransaction(tx =>
        {
            TableSet<Guid, Stage3ItemRow> table = tx.Table<Guid, Stage3ItemRow>();
            byte[] payload = new byte[512];
            for (int i = 0; i < count; i++)
            {
                Guid id = Guid.NewGuid();
                ids.Add(id);
                payload[0] = (byte)(i & 0xFF);
                _ = table.Insert(new Stage3ItemRow
                {
                    Id = id,
                    UniqueCode = $"code_{i:D4}",
                    Tag = $"tag_{i % 10}",
                    Score = i,
                    Group = i % 10,
                    Seq = i,
                    Payload = (byte[])payload.Clone(),
                });
            }
        });
    }

    private static string SingleSnapshotFile(IStorageDevice device)
    {
        IReadOnlyList<string> files = device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].StartsWith("snap_", StringComparison.Ordinal) && files[i].EndsWith(".dat", StringComparison.Ordinal))
            {
                return files[i];
            }
        }

        throw new InvalidOperationException("No snapshot file found.");
    }

    private static long FindLastIndexBlockPayloadOffset(InMemoryStorageDevice device, string snapName)
    {
        using IStorageFile file = device.OpenFile(snapName, writable: false);
        byte[] all = new byte[(int)file.Length];
        Assert.Equal(all.Length, file.ReadAt(0L, all));

        ReadOnlySpan<byte> magic = "NIDX"u8;
        int idx = all.AsSpan().LastIndexOf(magic);
        return idx;
    }

    private static Bytes32 CreateKey(byte seed)
    {
        byte[] raw = new byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = unchecked((byte)(seed + i));
        }

        return new Bytes32(raw);
    }

    private sealed class CountingStorageDevice(IStorageDevice inner) : IStorageDevice
    {
        private long _bytesRead;
        private long _swapBytesWritten;

        public long BytesRead => Volatile.Read(ref _bytesRead);

        public long SwapBytesWritten => Volatile.Read(ref _swapBytesWritten);

        public bool FileExists(string relativePath) => inner.FileExists(relativePath);

        public IReadOnlyList<string> ListFiles() => inner.ListFiles();

        public void DeleteFile(string relativePath) => inner.DeleteFile(relativePath);

        public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
            => inner.MoveFile(sourceRelativePath, destinationRelativePath, overwrite);

        public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
            => new CountingFile(
                inner.OpenFile(relativePath, writable, truncate),
                this,
                relativePath.StartsWith("tier_", StringComparison.Ordinal));

        public void Dispose()
        {
        }

        private sealed class CountingFile(IStorageFile file, CountingStorageDevice owner, bool isSwap) : IStorageFile
        {
            public long Length => file.Length;

            public int ReadAt(long offset, Span<byte> destination)
            {
                int read = file.ReadAt(offset, destination);
                _ = Interlocked.Add(ref owner._bytesRead, read);
                return read;
            }

            public void WriteAt(long offset, ReadOnlySpan<byte> source)
            {
                if (isSwap)
                {
                    _ = Interlocked.Add(ref owner._swapBytesWritten, source.Length);
                }

                file.WriteAt(offset, source);
            }

            public void SetLength(long length) => file.SetLength(length);

            public void Flush(bool flushToDisk) => file.Flush(flushToDisk);

            public void Dispose() => file.Dispose();
        }
    }
}
