// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Options;

namespace Nalix.Database.Tests;

[Table("bulk_tiered_msg", EvictionPolicy = TableEvictionPolicy.Tiered)]
[Index(nameof(ExpiresAt), IsOrdered = true)]
[Index(nameof(Group))]
public partial struct BulkTieredMsg
{
    [Key]
    public ulong Id;

    public long ExpiresAt;

    public long Group;

    public byte[] Payload;
}

public sealed class TieredBulkDeleteTests
{
    private const int RowCount = 12_000;
    private const int PayloadBytes = 1000;
    private const long Budget = 1L << 20;

    private static DatabaseDataSource Open(string dir)
        => new DatabaseDataSourceBuilder()
            .UseDirectory(dir)
            .Configure(static (DatabaseOptions o) => o.TieredMemoryBudgetBytes = Budget)
            .RegisterTable<BulkTieredMsg>()
            .Build();

    private static void Populate(DatabaseDataSource db, int rows, int start = 0)
    {
        for (int from = start; from < start + rows; from += 1000)
        {
            _ = db.ExecuteTransaction(from, static (tx, start) =>
            {
                for (int i = start; i < start + 1000; i++)
                {
                    byte[] payload = new byte[PayloadBytes];
                    payload[0] = (byte)i;
                    payload[^1] = (byte)(i >> 8);
                    _ = tx.Insert(new BulkTieredMsg { Id = (ulong)i + 1UL, ExpiresAt = i % 50 == 0 ? 1L : 0L, Group = i % 100, Payload = payload });
                }
            });
        }
    }

    private static string NewDir() => Path.Combine(Path.GetTempPath(), $"nalix_bulkdel_{Guid.NewGuid():N}");

    private static void Cleanup(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ExecuteDeleteByRange_SpreadOverTieredTable_StaysNearBudgetBeforeCommit()
    {
        string dir = NewDir();
        try
        {
            using DatabaseDataSource db = Open(dir);
            Populate(db, RowCount);

            int deleted = 0;
            long residentInTransaction = 0L;
            _ = db.ExecuteTransaction(tx =>
            {
                deleted = tx.Table<ulong, BulkTieredMsg>().ExecuteDeleteByRange(BulkTieredMsg.IndexByExpiresAt, 1L, 1L);
                residentInTransaction = db.TieredResidentBytes;
            });

            Assert.Equal(RowCount / 50, deleted);

            // Without page-by-page eviction every touched page (all of them, ~12 MB) stays resident until the commit.
            Assert.True(residentInTransaction < 4L * Budget, $"resident {residentInTransaction} exceeded the bound");
            db.Read(static snap =>
            {
                Assert.Equal(RowCount - (RowCount / 50), snap.Count<ulong, BulkTieredMsg>());
                Assert.False(snap.TryFindByKey<ulong, BulkTieredMsg>(1UL, out _));
                Assert.True(snap.TryFindByKey<ulong, BulkTieredMsg>(2UL, out BulkTieredMsg kept));
                Assert.Equal(PayloadBytes, kept.Payload.Length);
            });
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void ExecuteDeleteByRange_TransactionRollsBack_RestoresRowsEvictedMidDelete()
    {
        string dir = NewDir();
        try
        {
            using DatabaseDataSource db = Open(dir);
            Populate(db, RowCount);

            _ = Assert.Throws<InvalidOperationException>(() => db.ExecuteTransaction(static tx =>
            {
                int deleted = tx.Table<ulong, BulkTieredMsg>().ExecuteDeleteByRange(BulkTieredMsg.IndexByExpiresAt, 1L, 1L);
                Assert.Equal(RowCount / 50, deleted);
                throw new InvalidOperationException("abort");
            }));

            db.Read(static snap =>
            {
                Assert.Equal(RowCount, snap.Count<ulong, BulkTieredMsg>());
                for (ulong id = 1UL; id <= RowCount; id += 50UL)
                {
                    Assert.True(snap.TryFindByKey<ulong, BulkTieredMsg>(id, out BulkTieredMsg row), $"row {id} missing after rollback");
                    Assert.Equal(1L, row.ExpiresAt);
                    Assert.Equal(PayloadBytes, row.Payload.Length);
                    Assert.Equal((byte)(id - 1UL), row.Payload[0]);
                }
            });
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void ExecuteDelete_PredicateOverTieredTable_DeletesMatchesAndStaysNearBudget()
    {
        string dir = NewDir();
        try
        {
            using DatabaseDataSource db = Open(dir);
            Populate(db, RowCount);

            int deleted = 0;
            long residentInTransaction = 0L;
            _ = db.ExecuteTransaction(tx =>
            {
                deleted = tx.Table<ulong, BulkTieredMsg>().ExecuteDelete(static (in BulkTieredMsg row) => row.ExpiresAt == 1L);
                residentInTransaction = db.TieredResidentBytes;
            });

            Assert.Equal(RowCount / 50, deleted);
            Assert.True(residentInTransaction < 4L * Budget, $"resident {residentInTransaction} exceeded the bound");
            db.Read(static snap => Assert.Equal(RowCount - (RowCount / 50), snap.Count<ulong, BulkTieredMsg>()));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void ExecuteDeleteByIndex_AfterReopen_DeletesOnlyMatchingGroup()
    {
        string dir = NewDir();
        try
        {
            using (DatabaseDataSource db = Open(dir))
            {
                Populate(db, RowCount);
            }

            using DatabaseDataSource reopened = Open(dir);
            int deleted = 0;
            _ = reopened.ExecuteTransaction(tx =>
                deleted = tx.Table<ulong, BulkTieredMsg>().ExecuteDeleteByIndex(BulkTieredMsg.IndexByGroup, 7L));

            Assert.Equal(RowCount / 100, deleted);
            reopened.Read(static snap =>
            {
                Assert.Equal(RowCount - (RowCount / 100), snap.Count<ulong, BulkTieredMsg>());
                Assert.False(snap.TryFindByKey<ulong, BulkTieredMsg>(8UL, out _));
                Assert.True(snap.TryFindByKey<ulong, BulkTieredMsg>(9UL, out _));
            });
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public void IndexResidentBytes_MoreRows_GrowsAndAppearsInReport()
    {
        string dir = NewDir();
        try
        {
            using DatabaseDataSource db = Open(dir);
            long empty = db.IndexResidentBytes;
            Populate(db, 1000);
            long small = db.IndexResidentBytes;
            Populate(db, 9000, 1000);
            long large = db.IndexResidentBytes;

            Assert.True(small > empty);
            Assert.True(large > small * 4L, $"small={small} large={large}");
            Assert.Contains("indexResident=" + large.ToString(System.Globalization.CultureInfo.InvariantCulture) + "B", db.GenerateReport(), StringComparison.Ordinal);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
