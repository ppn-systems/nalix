// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Mvcc;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Storage;

public sealed class TieredSnapshotPagesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenTieredSnapshotLoaded_WritesNoSwapAndFaultsFromSnapshot(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_stage2_noswap_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key = CreateKey(0x21);
            using (DatabaseDataSource seed = OpenDb(dir, encrypted, key, budgetBytes: 8192L))
            {
                SeedRows(seed, 1, 600);
                _ = seed.CreateSnapshot(pruneWalSegments: true);
            }

            using DatabaseDataSource reopened = OpenDb(dir, encrypted, key, budgetBytes: 8192L);
            Assert.True(reopened.EvictedPageCount > 0);
            Assert.False(File.Exists(Path.Combine(dir, "tier_swap.swp")));
            Assert.Contains("swapWrites=0", reopened.GenerateReport(), StringComparison.Ordinal);

            reopened.Read(static snap =>
            {
                for (ulong id = 1UL; id <= 600UL; id += 37UL)
                {
                    Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(id, out RegTieredLogRow row));
                    Assert.Equal($"row_payload_{id:D4}", row.Payload);
                }
            });

            // Reading clean pages and re-evicting them still writes no swap file.
            _ = reopened.EvictColdPages(0L);
            Assert.False(File.Exists(Path.Combine(dir, "tier_swap.swp")));
            Assert.Contains("swapWrites=0", reopened.GenerateReport(), StringComparison.Ordinal);
        }
        finally
        {
            CleanupDirectory(dir);
        }
    }

    [Fact]
    public void RecoverState_WhenWalUpdatesOnePageAfterSnapshot_OnlyDirtyPageSpillsToSwap()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource seed = OpenInMemory(device, budgetBytes: 8192L))
        {
            SeedRows(seed, 1, 500);
            _ = seed.CreateSnapshot(pruneWalSegments: true);

            // Mutate only a single row after the snapshot so only one page is dirty in WAL.
            _ = seed.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
                Assert.True(table.TryFindByKey(1UL, out RegTieredLogRow row));
                row.Payload = "updated_in_wal";
                Assert.True(table.Update(in row));
            });
        }

        using DatabaseDataSource reopened = OpenInMemory(device, budgetBytes: 8192L);
        // Touch a different page so dirty page 0 is no longer the single hottest page kept by MinResidentPagesPerTieredTable = 1.
        reopened.Read(static snap => Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(400UL, out _)));
        _ = reopened.EvictColdPages(0L);
        Assert.Contains("swapWrites=1", reopened.GenerateReport(), StringComparison.Ordinal);

        reopened.Read(static snap =>
        {
            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(1UL, out RegTieredLogRow updated));
            Assert.Equal("updated_in_wal", updated.Payload);
            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(400UL, out RegTieredLogRow clean));
            Assert.Equal("row_payload_0400", clean.Payload);
        });
    }

    [Fact]
    public void CreateSnapshot_WhenRebasedAndPurged_RepointsPagesAndPrunesOldSnapshot()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenInMemory(device, budgetBytes: 8192L);
        SeedRows(db, 1, 500);
        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

        string firstSnap = SingleSnapshotFile(device);
        _ = db.EvictColdPages(0L);

        // Mutate one row, take a second snapshot with purgeRetainedSnapshots=true; old snapshot must be pruned
        // once pages adopt the new snapshot, and reads must fault from the new snapshot cleanly.
        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            Assert.True(table.TryFindByKey(250UL, out RegTieredLogRow row));
            row.Payload = "second_snapshot_value";
            Assert.True(table.Update(in row));
        });

        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        string secondSnap = SingleSnapshotFile(device);
        Assert.NotEqual(firstSnap, secondSnap);
        Assert.False(device.FileExists(firstSnap));

        _ = db.EvictColdPages(0L);
        db.Read(static snap =>
        {
            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(1UL, out RegTieredLogRow first));
            Assert.Equal("row_payload_0001", first.Payload);
            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(250UL, out RegTieredLogRow mid));
            Assert.Equal("second_snapshot_value", mid.Payload);
        });
    }

    [Fact]
    public void RotateEncryptionKey_WhenReencryptingWithEvictedSnapshotPages_SucceedsAndReadsWork()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_stage2_rotate_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key1 = CreateKey(0x31);
            Bytes32 key2 = CreateKey(0x57);
            using (DatabaseDataSource seed = OpenDb(dir, encrypted: true, key1, budgetBytes: 8192L))
            {
                SeedRows(seed, 1, 500);
                _ = seed.CreateSnapshot(pruneWalSegments: true);
            }

            using (DatabaseDataSource reopened = OpenDb(dir, encrypted: true, key1, budgetBytes: 8192L))
            {
                // Dirty one page so BOTH SnapshotPageSource and TieredSwapFile hold open encrypted handles.
                _ = reopened.ExecuteTransaction(static tx =>
                {
                    TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
                    Assert.True(table.TryFindByKey(1UL, out RegTieredLogRow row));
                    row.Payload = "dirty_before_rotate";
                    Assert.True(table.Update(in row));
                });

                _ = reopened.EvictColdPages(0L);
                Assert.True(reopened.EvictedPageCount > 0);

                reopened.RotateEncryptionKey(key2, reencryptFiles: true);

                reopened.Read(static snap =>
                {
                    Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(1UL, out RegTieredLogRow dirty));
                    Assert.Equal("dirty_before_rotate", dirty.Payload);
                    Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(450UL, out RegTieredLogRow clean));
                    Assert.Equal("row_payload_0450", clean.Payload);
                });
            }

            using DatabaseDataSource withNewKey = OpenDb(dir, encrypted: true, key2, budgetBytes: 8192L);
            withNewKey.Read(static snap =>
            {
                Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(1UL, out RegTieredLogRow dirty));
                Assert.Equal("dirty_before_rotate", dirty.Payload);
                Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(450UL, out RegTieredLogRow clean));
                Assert.Equal("row_payload_0450", clean.Payload);
            });
        }
        finally
        {
            CleanupDirectory(dir);
        }
    }

    [Fact]
    public void RollbackAndMvcc_WhenPagesEvictedFromSnapshot_PreserveConsistentRows()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource seed = OpenInMemory(device, budgetBytes: 8192L))
        {
            SeedRows(seed, 1, 400);
            _ = seed.CreateSnapshot(pruneWalSegments: true);
        }

        using DatabaseDataSource db = OpenInMemory(device, budgetBytes: 8192L);
        _ = db.EvictColdPages(0L);

        using MvccSnapshot mvcc = db.CaptureMvccSnapshot();

        // Insert into a page, trigger eviction, then throw to force rollback (UndoInsert on potentially evicted page).
        _ = Assert.Throws<InvalidOperationException>(() =>
        {
            _ = db.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
                Assert.True(table.Delete(1UL));
                for (int i = 0; i < 200; i++)
                {
                    _ = table.Insert(new RegTieredLogRow { Payload = $"rollback_temp_{i}" });
                }

                throw new InvalidOperationException("Abort transaction");
            });
        });

        db.Read(static snap =>
        {
            Assert.Equal(400, snap.Count<ulong, RegTieredLogRow>());
            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(1UL, out RegTieredLogRow restored));
            Assert.Equal("row_payload_0001", restored.Payload);
        });

        int mvccCount = 0;
        foreach (RegTieredLogRow _ in mvcc.Scan<RegTieredLogRow>())
        {
            mvccCount++;
        }

        Assert.Equal(400, mvccCount);
    }

    [Fact]
    public void OpenRescue_WhenOneTieredPageBlockIsCorrupt_RecoversOtherPagesWithoutModifyingFiles()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource seed = OpenInMemory(device, budgetBytes: 8192L))
        {
            SeedRows(seed, 1, 500);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        // Flip a byte inside the first page block payload (just past the 24-byte header + 12-byte frame header + 28-byte record header).
        string snapFile = SingleSnapshotFile(device);
        device.CorruptFileByte(snapFile, offset: 80L);

        // Normal open must still refuse the damaged snapshot.
        _ = Assert.Throws<DatabasePageDamagedException>(() => OpenInMemory(device, budgetBytes: 8192L));

        using DatabaseRescueResult rescue = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = 8192L;
                opts.MinResidentPagesPerTieredTable = 1;
            })
            .RegisterTable<RegTieredLogRow>()
            .OpenRescue();

        Assert.False(rescue.Report.IsComplete);
        Assert.NotEmpty(rescue.Report.Damages);
        Assert.False(device.FileExists("tier_swap.swp"));

        // Page 0 (64 rows) was corrupted; all remaining 436 rows in intact page blocks are recovered.
        int recovered = rescue.DataSource.Read(static snap => snap.Count<ulong, RegTieredLogRow>());
        Assert.Equal(436, recovered);
    }

    [Fact]
    public void Open_WhenCrashLeftTempSnapshot_DeletesTempAndLoadsCommittedSnapshot()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource seed = OpenInMemory(device, budgetBytes: 8192L))
        {
            SeedRows(seed, 1, 300);
            _ = seed.CreateSnapshot(pruneWalSegments: true);
        }

        // Simulate a crash mid-snapshot leaving a truncated snap_*.tmp alongside the committed snapshot.
        using (IStorageFile tmp = device.OpenFile("snap_00000000000000000999.tmp", writable: true, truncate: true))
        {
            tmp.WriteAt(0L, "NLXSNP_TRUNCATED"u8);
        }

        using DatabaseDataSource reopened = OpenInMemory(device, budgetBytes: 8192L);
        Assert.False(device.FileExists("snap_00000000000000000999.tmp"));
        Assert.Equal(300, reopened.Read(static snap => snap.Count<ulong, RegTieredLogRow>()));
    }

    private static DatabaseDataSource OpenDb(string dir, bool encrypted, Bytes32 key, long budgetBytes)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseDirectory(dir)
            .Configure(opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = budgetBytes;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<RegTieredLogRow>();
        if (encrypted)
        {
            _ = builder.UseEncryption(key);
        }

        return builder.Build();
    }

    private static DatabaseDataSource OpenInMemory(InMemoryStorageDevice device, long budgetBytes)
        => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = budgetBytes;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<RegTieredLogRow>()
            .Build();

    private static void SeedRows(DatabaseDataSource db, int startId, int count)
    {
        _ = db.ExecuteTransaction((startId, count), static (tx, state) =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (int i = 0; i < state.count; i++)
            {
                int id = state.startId + i;
                _ = table.Insert(new RegTieredLogRow { Payload = $"row_payload_{id:D4}" });
            }
        });
    }

    private static string SingleSnapshotFile(IStorageDevice device)
    {
        IReadOnlyList<string> files = device.ListFiles();
        string? found = null;
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].StartsWith("snap_", StringComparison.Ordinal) && files[i].EndsWith(".dat", StringComparison.Ordinal))
            {
                Assert.Null(found);
                found = files[i];
            }
        }

        Assert.NotNull(found);
        return found!;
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

    private static void CleanupDirectory(string dir)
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
