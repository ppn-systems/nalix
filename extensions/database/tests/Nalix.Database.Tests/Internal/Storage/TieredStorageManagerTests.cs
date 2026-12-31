// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Storage;

public sealed class TieredStorageManagerTests
{
    [Fact]
    public async Task EvictIfNeeded_WhenMemoryBudgetExceeded_FaultsInConcurrentlyAndRecoversFromSnapshot()
    {
        using InMemoryStorageDevice device = new();

        using (TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b =>
        {
            _ = b.UseStorageDevice(device)
                .Configure(static opts =>
                {
                    opts.PageSlotCapacity = 64;
                    opts.TieredMemoryBudgetBytes = 8192L;
                    opts.MinResidentPagesPerTieredTable = 1;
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
                if (string.Equals(files[i], "tier_swap.swp", StringComparison.Ordinal))
                {
                    hasTierFile = true;
                    break;
                }
            }
            Assert.True(hasTierFile);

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

        using (TieredAndFilesDbContext reopened = TieredAndFilesDbContext.Create(b =>
        {
            _ = b.UseStorageDevice(device)
                .Configure(static opts =>
                {
                    opts.PageSlotCapacity = 64;
                    opts.TieredMemoryBudgetBytes = 8192L;
                    opts.MinResidentPagesPerTieredTable = 1;
                });
        }))
        {
            Assert.Equal(600, reopened.AuditLogs.Count);
            Assert.True(reopened.EvictedPageCount > 0);
            Assert.True(reopened.TieredResidentBytes <= 8192L);
            Assert.True(reopened.AuditLogs.TryFind(5UL, out ColdAuditLogRow row5));
            Assert.Equal("mutated_after_evict", row5.Message);

            _ = reopened.EvictColdPages(0L);
            Assert.False(device.FileExists("tier_swap.swp"));

            // Mutate one row so its page becomes dirty relative to the snapshot, then touch another page so page 0
            // is eligible for eviction (MinResidentPagesPerTieredTable = 1) and spills into tier_swap.swp.
            _ = reopened.SaveChanges(static scope =>
            {
                Assert.True(scope.AuditLogs.TryFindByKey(1UL, out ColdAuditLogRow first));
                first.Message = "dirty_for_swap_check";
                Assert.True(scope.AuditLogs.Update(in first));
            });

            reopened.Read(static scope => Assert.True(scope.AuditLogs.TryFindByKey(550UL, out _)));

            _ = reopened.EvictColdPages(0L);
            Assert.True(device.FileExists("tier_swap.swp"));
            CorruptEverySwapSlot(device, "tier_swap.swp");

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
    public async Task CreateSnapshot_WhenConcurrentWithMultiThreadedTieredReads_PreservesConsistentReads()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = 4096L;
                opts.MinResidentPagesPerTieredTable = 2;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<RegTieredLogRow>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (int i = 1; i <= 400; i++)
            {
                _ = table.Insert(new RegTieredLogRow { Payload = $"tiered_str_{i}" });
            }
        });

        Assert.True(db.EvictedPageCount > 0);
        int baselineEvicted = db.EvictedPageCount;

        using CancellationTokenSource cts = new();
        Task snapshotTask = Task.Run(() =>
        {
            for (int i = 0; i < 6 && !cts.IsCancellationRequested; i++)
            {
                _ = db.CreateSnapshot(pruneWalSegments: false);
            }
        }, cts.Token);

        Task[] readers = new Task[6];
        for (int t = 0; t < readers.Length; t++)
        {
            readers[t] = Task.Run(() =>
            {
                for (int r = 0; r < 10; r++)
                {
                    db.Read(static snap =>
                    {
                        for (ulong id = 1UL; id <= 400UL; id += 40UL)
                        {
                            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(id, out RegTieredLogRow row));
                            Assert.Equal($"tiered_str_{id}", row.Payload);
                        }
                    });
                }
            });
        }

        await Task.WhenAll([snapshotTask, .. readers]);

        // After the snapshots above rebased clean pages onto snap_*.dat, dirty page 0 and touch two later pages
        // (MinResidentPagesPerTieredTable = 2) so EvictColdPages evicts dirty page 0 into tier_swap.swp.
        _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            Assert.True(table.TryFindByKey(1UL, out RegTieredLogRow row));
            row.Payload = "dirty_after_snapshot";
            Assert.True(table.Update(in row));
        });

        db.Read(static snap =>
        {
            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(250UL, out _));
            Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(390UL, out _));
        });

        _ = db.EvictColdPages(0L);
        Assert.True(device.FileExists("tier_swap.swp"));
        int evictedBeforeCorrupt = db.EvictedPageCount;
        Assert.True(evictedBeforeCorrupt >= baselineEvicted);

        CorruptEverySwapSlot(device, "tier_swap.swp");
        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            db.Read(static snap =>
            {
                foreach (RegTieredLogRow _ in snap.Scan<RegTieredLogRow>())
                {
                }
            });
        });

        Assert.Equal(evictedBeforeCorrupt, db.EvictedPageCount);
    }

    // Swap records live in 4 KiB-aligned slots; corrupt the raw-length field of every slot so whichever
    // evicted page is faulted in next fails verification.
    private static void CorruptEverySwapSlot(InMemoryStorageDevice device, string swapFile)
    {
        long length;
        using (Abstractions.Storage.IStorageFile file = device.OpenFile(swapFile, writable: false))
        {
            length = file.Length;
        }

        for (long offset = 16L; offset < length; offset += 4096L)
        {
            device.CorruptFileByte(swapFile, offset);
        }
    }
}