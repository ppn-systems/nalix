// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Storage;

[Table("harden_ordered", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct HardenOrderedRow
{
    [Key]
    [AutoIncrement]
    public ulong Id { get; set; }

    [Index(IsOrdered = true)]
    public int Score { get; set; }

    [Index]
    public string Tag { get; set; }

    public byte[] Payload { get; set; }
}

[Table("harden_numeric", EvictionPolicy = TableEvictionPolicy.Tiered)]
[Index(nameof(Bucket), nameof(CompositePrice))]
public partial struct HardenNumericRow
{
    [Key]
    public ulong Id { get; set; }

    [Index(IsUnique = true)]
    public decimal? NullablePrice { get; set; }

    [Index]
    public double? NullableRatio { get; set; }

    public int Bucket { get; set; }

    public decimal CompositePrice { get; set; }
}

[Table("harden_evolve", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct HardenEvolveV1Row
{
    [Key]
    public ulong Id { get; set; }

    public int GroupId { get; set; }

    public string Name { get; set; }
}

[Table("harden_evolve", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct HardenEvolveV2Row
{
    [Key]
    public ulong Id { get; set; }

    [Index(IsOrdered = true)]
    public int GroupId { get; set; }

    public string Name { get; set; }
}

[Table("harden_empty", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct HardenEmptyRow
{
    [Key]
    public ulong Id { get; set; }

    public string Value { get; set; }
}

public sealed class TieredHardeningTests
{
    [Fact]
    public void OrderedIndexUpdate_WhenSameScoreExistsOnDiskAndOverlay_PreservesBothRowsAndRollback()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource seed = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            _ = seed.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, HardenOrderedRow> table = tx.Table<ulong, HardenOrderedRow>();
                _ = table.Insert(new HardenOrderedRow { Score = 10, Tag = "r1", Payload = new byte[512] });
            });
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        using (DatabaseDataSource db = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: false))
        {
            // Insert Row 2 into overlay with the exact same Score = 10 as disk-resident Row 1.
            ulong row2Id = 0UL;
            _ = db.ExecuteTransaction(tx =>
            {
                TableSet<ulong, HardenOrderedRow> table = tx.Table<ulong, HardenOrderedRow>();
                HardenOrderedRow inserted = table.Insert(new HardenOrderedRow { Score = 10, Tag = "r2", Payload = new byte[512] });
                row2Id = inserted.Id;
            });
            Assert.Equal(2UL, row2Id);

            // Update disk-resident Row 1 (Score 10 -> 20) — must not corrupt Row 2's overlay index entry.
            _ = db.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, HardenOrderedRow> table = tx.Table<ulong, HardenOrderedRow>();
                Assert.True(table.TryFindByKey(1UL, out HardenOrderedRow r1));
                r1.Score = 20;
                Assert.True(table.Update(in r1));
            });

            db.Read(static snap =>
            {
                ReadTableSet<ulong, HardenOrderedRow> table = snap.Table<ulong, HardenOrderedRow>();
                Assert.Equal([2UL], CollectOrderedIds(table.WhereRange(HardenOrderedRow.IndexByScore, 10, 10)));
                Assert.Equal([1UL], CollectOrderedIds(table.WhereRange(HardenOrderedRow.IndexByScore, 20, 20)));
            });

            // Rollback an update that touches Row 2 back and forth, verify no drift.
            _ = Assert.Throws<InvalidOperationException>(() => db.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, HardenOrderedRow> table = tx.Table<ulong, HardenOrderedRow>();
                Assert.True(table.TryFindByKey(2UL, out HardenOrderedRow r2));
                r2.Score = 25;
                Assert.True(table.Update(in r2));
                throw new InvalidOperationException("force rollback");
            }));

            db.Read(static snap =>
            {
                ReadTableSet<ulong, HardenOrderedRow> table = snap.Table<ulong, HardenOrderedRow>();
                Assert.Equal([2UL], CollectOrderedIds(table.WhereRange(HardenOrderedRow.IndexByScore, 10, 10)));
                Assert.Equal([1UL], CollectOrderedIds(table.WhereRange(HardenOrderedRow.IndexByScore, 20, 20)));
            });

            _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        // Reopen and verify merged snapshot persisted exact index entries.
        using DatabaseDataSource reopened = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: true);
        reopened.Read(static snap =>
        {
            ReadTableSet<ulong, HardenOrderedRow> table = snap.Table<ulong, HardenOrderedRow>();
            Assert.Equal([2UL], CollectOrderedIds(table.WhereRange(HardenOrderedRow.IndexByScore, 10, 10)));
            Assert.Equal([1UL], CollectOrderedIds(table.WhereRange(HardenOrderedRow.IndexByScore, 20, 20)));
        });
    }

    [Fact]
    public void HashIndex_WhenNullableDecimalDoubleOrCompositeTuple_FindsNormalizedKeysAndEnforcesUniqueness()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource seed = OpenNumeric(device, verifyOnOpen: true))
        {
            _ = seed.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, HardenNumericRow> table = tx.Table<ulong, HardenNumericRow>();
                _ = table.Insert(new HardenNumericRow
                {
                    Id = 1UL,
                    NullablePrice = 1.00m,
                    NullableRatio = -0.0,
                    Bucket = 7,
                    CompositePrice = 12.500m,
                });
                _ = table.Insert(new HardenNumericRow
                {
                    Id = 2UL,
                    NullablePrice = null,
                    NullableRatio = BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0002L),
                    Bucket = 8,
                    CompositePrice = -0.00m,
                });
            });
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        using DatabaseDataSource db = OpenNumeric(device, verifyOnOpen: false);
        db.Read(static snap =>
        {
            ReadTableSet<ulong, HardenNumericRow> table = snap.Table<ulong, HardenNumericRow>();

            // 1.0m must match persisted 1.00m on disk-backed unique nullable decimal index.
            Assert.True(table.TryFindByUniqueIndex(HardenNumericRow.IndexByNullablePrice, 1.0m, out HardenNumericRow byPrice));
            Assert.Equal(1UL, byPrice.Id);

            // +0.0 must match persisted -0.0 on disk-backed nullable double index.
            Assert.Equal([1UL], CollectNumericIds(table.WhereIndex(HardenNumericRow.IndexByNullableRatio, 0.0)));

            // Canonical NaN must match non-canonical NaN payload persisted on disk.
            Assert.Equal([2UL], CollectNumericIds(table.WhereIndex(HardenNumericRow.IndexByNullableRatio, double.NaN)));

            // Composite (int, decimal) must match normalized decimal scale (12.5m vs 12.500m and 0m vs -0.00m).
            Assert.Equal([1UL], CollectNumericIds(table.WhereIndex(HardenNumericRow.IndexByBucketAndCompositePrice, (7, 12.5m))));
            Assert.Equal([2UL], CollectNumericIds(table.WhereIndex(HardenNumericRow.IndexByBucketAndCompositePrice, (8, 0m))));
        });

        // Unique nullable decimal index must reject 1.0m when 1.00m already lives on disk.
        _ = Assert.Throws<DuplicateKeyException>(() => db.ExecuteTransaction(static tx =>
            _ = tx.Table<ulong, HardenNumericRow>().Insert(new HardenNumericRow
            {
                Id = 3UL,
                NullablePrice = 1.0m,
                NullableRatio = 1.5,
                Bucket = 9,
                CompositePrice = 1m,
            })));
    }

    [Fact]
    public void OpenRescue_WhenPageOrDiskIndexDamaged_ReportsDamageEvenWithVerifyFalse()
    {
        // Case A: damaged page block + VerifyTieredPagesOnOpen = false.
        using (InMemoryStorageDevice device = new())
        {
            using (DatabaseDataSource seed = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: true))
            {
                SeedOrdered(seed, count: 1_500);
                _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
            }

            string snapName = SingleSnapshotFile(device);
            device.CorruptFileByte(snapName, offset: 80L);

            DatabaseRescueResult rescued = new DatabaseDataSourceBuilder()
                .UseStorageDevice(device)
                .Configure(static o =>
                {
                    o.TieredMemoryBudgetBytes = 65_536L;
                    o.VerifyTieredPagesOnOpen = false;
                })
                .RegisterTable<ulong, HardenOrderedRow>()
                .OpenRescue();

            using (rescued)
            {
                Assert.False(rescued.Report.IsComplete);
                Assert.NotEmpty(rescued.Report.Damages);
                // Remaining intact pages are readable without throwing.
                int recovered = rescued.DataSource.Read(static snap =>
                {
                    int total = 0;
                    foreach (HardenOrderedRow _ in snap.Table<ulong, HardenOrderedRow>().WhereRange(HardenOrderedRow.IndexByScore, int.MinValue, int.MaxValue))
                    {
                        total++;
                    }

                    return total;
                });
                Assert.True(recovered > 0 && recovered < 1_500);
            }
        }

        // Case B: intact page blocks, damaged disk index leaf block only (VerifyTieredPagesOnOpen = true and false).
        foreach (bool verifyOption in (bool[])[true, false])
        {
            using InMemoryStorageDevice device = new();
            using (DatabaseDataSource seed = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: true))
            {
                SeedOrdered(seed, count: 300);
                _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
            }

            string snapName = SingleSnapshotFile(device);
            long idxOffset = FindLastBlockPayloadOffset(device, snapName);
            Assert.True(idxOffset > 0L);
            device.CorruptFileByte(snapName, offset: idxOffset + 10L);

            DatabaseRescueResult rescued = new DatabaseDataSourceBuilder()
                .UseStorageDevice(device)
                .Configure(o =>
                {
                    o.TieredMemoryBudgetBytes = 65_536L;
                    o.VerifyTieredPagesOnOpen = verifyOption;
                })
                .RegisterTable<ulong, HardenOrderedRow>()
                .OpenRescue();

            using (rescued)
            {
                Assert.False(rescued.Report.IsComplete, $"Expected IsComplete=false when verifyOption={verifyOption}.");
                Assert.NotEmpty(rescued.Report.Damages);
                // All 300 rows live in intact pages and are rebuilt cleanly.
                Assert.Equal(300, rescued.DataSource.Read(static snap => snap.Count<ulong, HardenOrderedRow>()));
            }
        }
    }

    [Fact]
    public void Insert_WhenTargetEvictedPageIsCorrupted_ThrowsWithoutLeavingPhantomSlot()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource seed = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            // Seed 50 rows so page 0 is partially filled (has free slots) and evicted on lazy reopen.
            SeedOrdered(seed, count: 50);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        string snapName = SingleSnapshotFile(device);
        device.CorruptFileByte(snapName, offset: 80L);

        using DatabaseDataSource db = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: false);
        Assert.Equal(50, db.Read(static snap => snap.Count<ulong, HardenOrderedRow>()));

        // Insert targets free slot on evicted corrupted page 0 -> must throw DatabaseCorruptionException cleanly.
        _ = Assert.Throws<DatabaseCorruptionException>(() => db.ExecuteTransaction(static tx =>
            _ = tx.Table<ulong, HardenOrderedRow>().Insert(new HardenOrderedRow
            {
                Score = 999,
                Tag = "new",
                Payload = [1, 2, 3],
            })));

        // Count must remain 50 (no phantom live slot left behind).
        Assert.Equal(50, db.Read(static snap => snap.Count<ulong, HardenOrderedRow>()));
    }

    [Fact]
    public void Dispose_WhenCheckpointOnDisposeEnabledOnTieredTable_PrunesSupersededSnapshots()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static o =>
            {
                o.TieredMemoryBudgetBytes = 65_536L;
                o.RetainedSnapshotCount = 1;
                o.CheckpointOnDispose = true;
            })
            .RegisterTable<ulong, HardenOrderedRow>()
            .Build())
        {
            SeedOrdered(db, count: 100);
            _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
            Assert.Single(SnapshotFiles(device));

            // Mutate after snapshot 1 so Dispose writes snapshot 2 and must prune snapshot 1.
            _ = db.ExecuteTransaction(static tx =>
                _ = tx.Table<ulong, HardenOrderedRow>().Insert(new HardenOrderedRow
                {
                    Score = 777,
                    Tag = "after",
                    Payload = [1, 2, 3],
                }));
        }

        Assert.Single(SnapshotFiles(device));
    }

    [Fact]
    public void Builder_WhenFallbackDefaultsDisableVerifyTieredPagesOnOpen_HonorsSetting()
    {
        using InMemoryStorageDevice inner = new();

        using (DatabaseDataSource seed = OpenOrdered(inner, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            SeedOrdered(seed, count: 300);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        string snapName = SingleSnapshotFile(inner);
        long snapshotLength;
        using (IStorageFile snapFile = inner.OpenFile(snapName, writable: false))
        {
            snapshotLength = snapFile.Length;
        }

        using CountingStorageDevice counting = new(inner);
        DatabaseOptions fallback = new()
        {
            TieredMemoryBudgetBytes = 65_536L,
            VerifyTieredPagesOnOpen = false,
        };

        using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(counting)
            .ApplyFallbackDefaults(fallback)
            .RegisterTable<ulong, HardenOrderedRow>()
            .Build();

        Assert.False(reopened.Options.VerifyTieredPagesOnOpen);
        Assert.True(counting.BytesRead < snapshotLength / 4L, $"Expected lazy open via fallback defaults, read {counting.BytesRead} / {snapshotLength} B.");
    }

    [Fact]
    public void CreateSnapshot_WhenSchemaEvolutionAddsIndexAtSameLsn_UpgradesAndPersistsDiskIndexes()
    {
        using InMemoryStorageDevice device = new();

        // 1. Seed with V1 (no secondary index) and snapshot at LSN 1.
        using (DatabaseDataSource v1 = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static o => o.TieredMemoryBudgetBytes = 65_536L)
            .RegisterTable<ulong, HardenEvolveV1Row>()
            .Build())
        {
            _ = v1.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, HardenEvolveV1Row> table = tx.Table<ulong, HardenEvolveV1Row>();
                for (int i = 0; i < 300; i++)
                {
                    _ = table.Insert(new HardenEvolveV1Row
                    {
                        Id = (ulong)(i + 1),
                        GroupId = i % 10,
                        Name = $"item_{i:D4}_{new string('x', 200)}",
                    });
                }
            });
            _ = v1.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        // 2. Reopen as V2 (added ordered index on GroupId) -> calls CreateSnapshot() at the SAME LSN without any new write.
        using (DatabaseDataSource v2 = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static o => o.TieredMemoryBudgetBytes = 65_536L)
            .RegisterTable<ulong, HardenEvolveV2Row>()
            .Build())
        {
            Assert.Equal(30, v2.Read(static snap =>
                snap.Table<ulong, HardenEvolveV2Row>().WhereRange(HardenEvolveV2Row.IndexByGroupId, 3, 3).Count()));
            _ = v2.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        string snapName = SingleSnapshotFile(device);
        long snapshotLength;
        using (IStorageFile snapFile = device.OpenFile(snapName, writable: false))
        {
            snapshotLength = snapFile.Length;
        }

        // 3. Reopen V2 lazily: upgraded snapshot must now contain disk indexes so open reads < 25% of snapshot bytes.
        using CountingStorageDevice counting = new(device);
        using DatabaseDataSource lazy = new DatabaseDataSourceBuilder()
            .UseStorageDevice(counting)
            .Configure(static o =>
            {
                o.TieredMemoryBudgetBytes = 65_536L;
                o.VerifyTieredPagesOnOpen = false;
            })
            .RegisterTable<ulong, HardenEvolveV2Row>()
            .Build();

        Assert.True(counting.BytesRead < snapshotLength / 4L, $"Expected upgraded disk indexes to load lazily ({counting.BytesRead} / {snapshotLength} B).");
        Assert.Equal(30, lazy.Read(static snap =>
            snap.Table<ulong, HardenEvolveV2Row>().WhereRange(HardenEvolveV2Row.IndexByGroupId, 3, 3).Count()));
    }

    [Fact]
    public void DuplicateKeysAcrossMultipleLeaves_WhenQueriedAndDeletedWithWalReplay_PreservesExactStateAndAutoIncrement()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource seed = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            // 700 rows sharing Score = 42 and Tag = "common" spans 3+ disk index leaf blocks (256 entries/leaf).
            _ = seed.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, HardenOrderedRow> table = tx.Table<ulong, HardenOrderedRow>();
                for (int i = 0; i < 700; i++)
                {
                    _ = table.Insert(new HardenOrderedRow
                    {
                        Score = i < 650 ? 42 : 100 + i,
                        Tag = i < 650 ? "common" : "rare",
                        Payload = new byte[256],
                    });
                }
            });
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);

            // Additional WAL mutations WITHOUT taking another snapshot to test WAL replay over lazy-opened disk indexes.
            _ = seed.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, HardenOrderedRow> table = tx.Table<ulong, HardenOrderedRow>();
                Assert.True(table.Delete(10UL));
                Assert.True(table.TryFindByKey(20UL, out HardenOrderedRow r20));
                r20.Score = 500;
                r20.Tag = "moved";
                Assert.True(table.Update(in r20));
                HardenOrderedRow added = table.Insert(new HardenOrderedRow { Score = 42, Tag = "common", Payload = [7] });
                Assert.Equal(701UL, added.Id);
            });
        }

        using DatabaseDataSource reopened = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: false);
        reopened.Read(static snap =>
        {
            ReadTableSet<ulong, HardenOrderedRow> table = snap.Table<ulong, HardenOrderedRow>();
            Assert.Equal(700, table.Count);
            Assert.Equal(649, table.WhereRange(HardenOrderedRow.IndexByScore, 42, 42).Count());
            Assert.Equal(649, table.WhereIndex(HardenOrderedRow.IndexByTag, "common").Count());
            Assert.Equal(1, table.WhereIndex(HardenOrderedRow.IndexByTag, "moved").Count());
            Assert.False(table.TryFindByKey(10UL, out _));
        });

        // AutoIncrement must continue at 702 after lazy reopen + WAL replay.
        ulong nextId = 0UL;
        _ = reopened.ExecuteTransaction(tx =>
        {
            HardenOrderedRow next = tx.Table<ulong, HardenOrderedRow>().Insert(new HardenOrderedRow
            {
                Score = 42,
                Tag = "common",
                Payload = [8],
            });
            nextId = next.Id;
        });
        Assert.Equal(702UL, nextId);

        // Bulk delete all 650 rows sharing Score = 42 spanning multiple leaves + overlay.
        int deleted = 0;
        _ = reopened.ExecuteTransaction(tx =>
            deleted = tx.Table<ulong, HardenOrderedRow>().ExecuteDeleteByRange(HardenOrderedRow.IndexByScore, 42, 42));
        Assert.Equal(650, deleted);
        Assert.Equal(51, reopened.Read(static snap => snap.Count<ulong, HardenOrderedRow>()));
    }

    [Fact]
    public async Task ConcurrentReaders_WhenFaultingEvictedPagesAndDiskLeavesWithSnapshots_ProduceConsistentResults()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource seed = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: true))
        {
            SeedOrdered(seed, count: 1_200);
            _ = seed.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        using DatabaseDataSource db = OpenOrdered(device, budgetBytes: 65_536L, verifyOnOpen: false);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));

        Task[] workers = new Task[8];
        for (int w = 0; w < 6; w++)
        {
            int workerId = w;
            workers[w] = Task.Run(() =>
            {
                for (int iter = 0; iter < 40; iter++)
                {
                    ulong key = (ulong)(((workerId * 173) + (iter * 29)) % 1_200) + 1UL;
                    db.Read(snap =>
                    {
                        ReadTableSet<ulong, HardenOrderedRow> table = snap.Table<ulong, HardenOrderedRow>();
                        Assert.True(table.TryFindByKey(key, out HardenOrderedRow row));
                        Assert.Equal((int)(key - 1UL), row.Score);
                        int rangeCount = table.WhereRange(HardenOrderedRow.IndexByScore, 100, 120).Count();
                        Assert.Equal(21, rangeCount);
                    });
                }
            }, cts.Token);
        }

        workers[6] = Task.Run(() =>
        {
            for (int iter = 0; iter < 15; iter++)
            {
                _ = db.EvictColdPages(0L);
            }
        }, cts.Token);

        workers[7] = Task.Run(() =>
        {
            for (int iter = 0; iter < 5; iter++)
            {
                _ = db.CreateSnapshot(pruneWalSegments: false, purgeRetainedSnapshots: false);
            }
        }, cts.Token);

        await Task.WhenAll(workers);
        Assert.Equal(1_200, db.Read(static snap => snap.Count<ulong, HardenOrderedRow>()));
    }

    [Fact]
    public void EmptyTieredTable_WhenSnapshottedAndReopened_DoesNotFailOrRetainStaleSnapshots()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static o =>
            {
                o.TieredMemoryBudgetBytes = 65_536L;
                o.RetainedSnapshotCount = 1;
            })
            .RegisterTable<ulong, HardenEmptyRow>()
            .Build())
        {
            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, HardenEmptyRow>().Insert(new HardenEmptyRow { Id = 1UL, Value = "temp" });
                Assert.True(tx.Table<ulong, HardenEmptyRow>().Delete(1UL));
            });
            _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        }

        using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static o =>
            {
                o.TieredMemoryBudgetBytes = 65_536L;
                o.VerifyTieredPagesOnOpen = false;
            })
            .RegisterTable<ulong, HardenEmptyRow>()
            .Build();

        Assert.Equal(0, reopened.Read(static snap => snap.Count<ulong, HardenEmptyRow>()));
        reopened.VerifyTieredIntegrity();
    }

    private static List<ulong> CollectOrderedIds(Nalix.Database.Queries.RangeQuery<HardenOrderedRow, int> query)
    {
        List<ulong> result = [];
        foreach (HardenOrderedRow row in query)
        {
            result.Add(row.Id);
        }

        return result;
    }

    private static List<ulong> CollectNumericIds(Nalix.Database.Queries.IndexQuery<HardenNumericRow> query)
    {
        List<ulong> result = [];
        foreach (HardenNumericRow row in query)
        {
            result.Add(row.Id);
        }

        return result;
    }

    private static DatabaseDataSource OpenOrdered(IStorageDevice device, long budgetBytes, bool verifyOnOpen)
        => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(o =>
            {
                o.TieredMemoryBudgetBytes = budgetBytes;
                o.VerifyTieredPagesOnOpen = verifyOnOpen;
            })
            .RegisterTable<ulong, HardenOrderedRow>()
            .Build();

    private static DatabaseDataSource OpenNumeric(IStorageDevice device, bool verifyOnOpen)
        => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(o =>
            {
                o.TieredMemoryBudgetBytes = 65_536L;
                o.VerifyTieredPagesOnOpen = verifyOnOpen;
            })
            .RegisterTable<ulong, HardenNumericRow>()
            .Build();

    private static void SeedOrdered(DatabaseDataSource db, int count)
    {
        _ = db.ExecuteTransaction(count, static (tx, total) =>
        {
            TableSet<ulong, HardenOrderedRow> table = tx.Table<ulong, HardenOrderedRow>();
            for (int i = 0; i < total; i++)
            {
                byte[] payload = new byte[512];
                BinaryPrimitives.WriteInt32LittleEndian(payload, i);
                _ = table.Insert(new HardenOrderedRow
                {
                    Score = i,
                    Tag = $"tag_{i % 16}",
                    Payload = payload,
                });
            }
        });
    }

    private static List<string> SnapshotFiles(IStorageDevice device)
        => [.. device.ListFiles().Where(static f => f.StartsWith("snap_", StringComparison.Ordinal) && f.EndsWith(".dat", StringComparison.Ordinal))];

    private static string SingleSnapshotFile(IStorageDevice device)
    {
        List<string> snaps = SnapshotFiles(device);
        Assert.Single(snaps);
        return snaps[0];
    }

    private static long FindLastBlockPayloadOffset(InMemoryStorageDevice device, string snapName)
    {
        using IStorageFile file = device.OpenFile(snapName, writable: false);
        byte[] all = new byte[(int)file.Length];
        Assert.Equal(all.Length, file.ReadAt(0L, all));
        return all.AsSpan().LastIndexOf("NIDX"u8);
    }

    private sealed class CountingStorageDevice(IStorageDevice inner) : IStorageDevice
    {
        private long _bytesRead;

        public long BytesRead => Volatile.Read(ref _bytesRead);

        public bool FileExists(string relativePath) => inner.FileExists(relativePath);

        public IReadOnlyList<string> ListFiles() => inner.ListFiles();

        public void DeleteFile(string relativePath) => inner.DeleteFile(relativePath);

        public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
            => inner.MoveFile(sourceRelativePath, destinationRelativePath, overwrite);

        public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
            => new CountingFile(inner.OpenFile(relativePath, writable, truncate), this);

        public void Dispose()
        {
        }

        private sealed class CountingFile(IStorageFile file, CountingStorageDevice owner) : IStorageFile
        {
            public long Length => file.Length;

            public int ReadAt(long offset, Span<byte> destination)
            {
                int read = file.ReadAt(offset, destination);
                _ = Interlocked.Add(ref owner._bytesRead, read);
                return read;
            }

            public void WriteAt(long offset, ReadOnlySpan<byte> source) => file.WriteAt(offset, source);

            public void SetLength(long length) => file.SetLength(length);

            public void Flush(bool flushToDisk) => file.Flush(flushToDisk);

            public void Dispose() => file.Dispose();
        }
    }
}
