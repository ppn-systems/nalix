// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Mvcc;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Mvcc;

public sealed class MvccSnapshotTests
{
    [Fact]
    public void CaptureMvccSnapshot_WhileConcurrentWritersMutateAndEvictPages_PreservesPointInTimeIsolation()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = 4096L;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<RegTieredLogRow>()
            .Build();

        _ = db.ExecuteTransaction(static tx =>
        {
            for (int i = 1; i <= 200; i++)
            {
                _ = tx.Insert(new RegTieredLogRow { Payload = $"v1_{i}" });
            }
        });

        using MvccSnapshot mvcc = db.CaptureMvccSnapshot();
        Assert.Equal(1UL, mvcc.Lsn.Value);
        Assert.Equal(200, mvcc.Count<RegTieredLogRow>());

        // Mutate, insert, delete, and force tiered eviction while MvccSnapshot is still held
        _ = db.ExecuteTransaction(static tx =>
        {
            for (ulong id = 1UL; id <= 100UL; id++)
            {
                _ = tx.Table<ulong, RegTieredLogRow>().Update(new RegTieredLogRow
                {
                    Id = id,
                    Payload = $"v2_{id}"
                });
            }

            _ = tx.Table<ulong, RegTieredLogRow>().Delete(150UL);
            _ = tx.Insert(new RegTieredLogRow { Payload = "v2_201" });
        });

        _ = db.EvictColdPages(0L);

        // MVCC snapshot must still see exact v1 state (200 rows, zero v2 mutations)
        int verified = 0;
        foreach (RegTieredLogRow row in mvcc.Query<RegTieredLogRow>())
        {
            Assert.StartsWith("v1_", row.Payload, StringComparison.Ordinal);
            verified++;
        }

        Assert.Equal(200, verified);

        int subsetCount = mvcc.Query<RegTieredLogRow>()
            .Where(static (in RegTieredLogRow r) => r.Id <= 50UL)
            .Skip(10)
            .Take(20)
            .Count();
        Assert.Equal(20, subsetCount);
    }
}
