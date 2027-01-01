// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Text;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Subscriptions;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests;

/// <summary>
/// A transaction that fails because the storage cannot be read leaves the store exactly as it was before it, or the store refuses
/// every further use until it is reopened.
/// </summary>
public sealed class FailedTransactionTests
{
    private const int ItemCount = 400;

    public static TheoryData<string, bool> Loads()
    {
        TheoryData<string, bool> data = [];
        foreach (string load in new[] { "update", "mixed", "replace", "insert-delete", "cascade", "swap", "bulk-delete", "late-row" })
        {
            data.Add(load, false);
            data.Add(load, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Loads))]
    public void ExecuteTransaction_WhenSnapshotReadsFailAtAnyPoint_LeavesStoreAsBefore(string load, bool encrypted)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        string expected;
        int failures = 0;
        using (DatabaseDataSource db = OpenSeeded(device, encrypted))
        {
            expected = Dump(db);

            // The reads of the transaction fail from the n-th one on; every n is tried until the transaction needs no more reads.
            for (int allowed = 0; ; allowed++)
            {
                _ = db.EvictColdPages(0L);
                FailReadsAfter(device, "snap_", allowed);
                Exception? failure = Record.Exception(() => db.ExecuteTransaction(tx =>
                {
                    Apply(tx, load);
                    throw new OperationCanceledException();
                }));
                device.FailReads = null;

                Assert.Equal(expected, Dump(db));
                if (failure is OperationCanceledException)
                {
                    break;
                }

                _ = Assert.IsType<IOException>(failure);
                failures++;
            }

            // The store is still usable and what it writes now is right.
            _ = db.ExecuteTransaction(tx => Apply(tx, load));
            expected = Dump(db);
            _ = db.CreateSnapshot();
        }

        Assert.True(failures > 1, $"only {failures} read failures");
        using DatabaseDataSource reopened = Open(device, encrypted);
        Assert.Equal(expected, Dump(reopened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteTransaction_WhenCallbackSwallowsReadFailure_CommitsRowsAndIndexesInStep(bool encrypted)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        string expected;
        using (DatabaseDataSource db = OpenSeeded(device, encrypted, budget: 1L))
        {
            int swallowed = 0;
            for (int allowed = 0; allowed < 24; allowed++)
            {
                _ = db.EvictColdPages(0L);
                ulong id = (ulong)(1 + (allowed * 7));
                _ = db.ExecuteTransaction(tx =>
                {
                    FailReadsAfter(device, "snap_", allowed % 8);
                    Action[] statements =
                    [
                        () => tx.Update(Item(id, "s" + allowed, 50_000 + allowed)),
                        () => tx.Table<ulong, UndoItemRow>().Delete(id + 1UL),
                        () => tx.Insert(Item(9_000UL + id, "n" + allowed, 60_000 + allowed)),
                    ];
                    swallowed += statements.Count(static s => Record.Exception(s) is IOException);
                    device.FailReads = null;
                });
                _ = Dump(db);
            }

            Assert.True(swallowed > 10, $"only {swallowed} read failures");
            expected = Dump(db);
            _ = db.CreateSnapshot();
        }

        using DatabaseDataSource reopened = Open(device, encrypted);
        Assert.Equal(expected, Dump(reopened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteTransaction_WhenUndoCannotReadSwap_RefusesEveryUseUntilReopened(bool encrypted)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        string expected;
        using (DatabaseDataSource db = OpenSeeded(device, encrypted, budget: 1L, checkpointOnDispose: true))
        {
            expected = Dump(db);
            _ = Assert.Throws<OperationCanceledException>(() => db.ExecuteTransaction(tx =>
            {
                // Spread over every page, so changed pages are evicted to the swap file before the transaction ends.
                Assert.Equal(ItemCount / 10, tx.Table<ulong, UndoItemRow>().ExecuteDeleteByIndex(UndoItemRow.IndexByGroup, 3L));
                device.FailReads = static path => path.StartsWith("tier_", StringComparison.Ordinal);
                throw new OperationCanceledException();
            }));

            // The error going away does not make the half undone tables right.
            device.FailReads = null;
            Action[] uses =
            [
                () => db.Read(static snap => snap.Count<ulong, UndoItemRow>()),
                () => db.Read(static snap => { _ = snap.Count<ulong, UndoItemRow>(); }),
                () => db.Read(1, static (snap, _) => snap.Count<ulong, UndoItemRow>()),
                () => db.ExecuteTransaction(static tx => { _ = tx.Insert(Item(7_000UL, "later", 70_000L)); }),
                () => db.CreateSnapshot(),
                () => db.CaptureMvccSnapshot().Dispose(),
                () => db.Subscriptions.Subscribe<UndoItemRow>(static (_, _) => { }, sendInitialSnapshot: true).Dispose(),
            ];
            foreach (Action use in uses)
            {
                InvalidOperationException refusal = Assert.Throws<InvalidOperationException>(use);
                Assert.Contains("reopen", refusal.Message, StringComparison.Ordinal);
                _ = Assert.IsType<IOException>(refusal.InnerException);
            }
        }

        using DatabaseDataSource reopened = Open(device, encrypted);
        Assert.Equal(expected, Dump(reopened));
    }

    [Fact]
    public void ExecuteTransaction_WhenStatementUndoFailsAndCallbackSwallowsIt_DoesNotCommit()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        string expected;
        using (DatabaseDataSource db = OpenSeeded(device, encrypted: false, budget: 1L))
        {
            expected = Dump(db);
            InvalidOperationException refusal = Assert.Throws<InvalidOperationException>(() => db.ExecuteTransaction(tx =>
            {
                // The snapshot fails in the middle of the bulk delete and the swap file when the statement is undone.
                int reads = 0;
                device.FailReads = path => path.StartsWith("tier_", StringComparison.Ordinal) || ++reads > 40;
                _ = Assert.Throws<IOException>(() => tx.Table<ulong, UndoItemRow>().ExecuteDeleteByIndex(UndoItemRow.IndexByGroup, 3L));
                device.FailReads = null;
            }));

            _ = Assert.IsType<IOException>(refusal.InnerException);
        }

        using DatabaseDataSource reopened = Open(device, encrypted: false);
        Assert.Equal(expected, Dump(reopened));
    }

    [Theory]
    [InlineData(WalSyncMode.FlushPerCommit)]
    [InlineData(WalSyncMode.Disabled)]
    public void ExecuteTransaction_WhenChangedRowsCannotBeReadAtCommit_LeavesStoreAsBefore(WalSyncMode mode)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = OpenSeeded(device, encrypted: false, budget: 1L, mode: mode);
        string expected = Dump(db);
        LogSequenceNumber lsn = db.CurrentLsn;
        int delivered = 0;
        using (db.Subscriptions.Subscribe<UndoItemRow>((_, changes) => delivered += changes.Length))
        {
            _ = Assert.Throws<IOException>(() => db.ExecuteTransaction(tx => UpdateThenFailFirstSwapRead(tx, device)));
            device.FailReads = null;

            Assert.Equal(expected, Dump(db));
            Assert.Equal(lsn, db.CurrentLsn);
            _ = db.ExecuteTransaction(static tx => { _ = tx.Insert(Item(7_000UL, "later", 70_000L)); });
        }

        Assert.Equal(1, delivered);
    }

    [Theory]
    [InlineData("insert", false)]
    [InlineData("insert", true)]
    [InlineData("update", false)]
    [InlineData("update", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    public void ExecuteTransaction_WhenRowChangeStopsHalfWay_IsUndoneOrRefusesFurtherUse(string change, bool swallowed)
    {
        int refusals = 0;
        for (int reads = 0; ; reads++)
        {
            using InMemoryStorageDevice device = new();
            bool failed = false;
            using (DatabaseDataSource db = OpenProbes(device))
            {
                _ = db.ExecuteTransaction(static tx => { _ = tx.Insert(new UndoProbeRow { Id = 1UL, Mark = 10L, Other = 1L }); });
                _ = Record.Exception(() => db.ExecuteTransaction(tx =>
                {
                    UndoProbeRow.Probe.ReadsBeforeFailure.Value = reads;
                    try
                    {
                        ChangeProbe(tx, change);
                    }
                    catch (NotSupportedException)
                    {
                        failed = true;
                        if (!swallowed)
                        {
                            throw;
                        }

                        // Going on with a change that alters nothing must not hide that the one before stopped half-way.
                        UndoProbeRow.Probe.ReadsBeforeFailure.Value = -1;
                        _ = Record.Exception(() => tx.Update(new UndoProbeRow { Id = 1UL, Mark = 10L, Other = 1L }));
                    }
                    finally
                    {
                        UndoProbeRow.Probe.ReadsBeforeFailure.Value = -1;
                    }
                }));

                if (failed)
                {
                    Exception? refusal = Record.Exception(() => AssertOnlyFirstProbe(db));
                    if (refusal is not null)
                    {
                        _ = Assert.IsType<InvalidOperationException>(refusal);
                        refusals++;
                    }
                }
            }

            if (!failed)
            {
                break;
            }

            using DatabaseDataSource reopened = OpenProbes(device);
            AssertOnlyFirstProbe(reopened);
        }

        Assert.True(refusals > 0);
    }

    [Fact]
    public void ExecuteTransaction_WhenSwapFileCannotBeOpenedAfterCommit_DoesNotReportCommitAsFailed()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = OpenSeeded(device, encrypted: false, budget: 1L);
        _ = db.EvictColdPages(0L);
        LogSequenceNumber before = db.CurrentLsn;
        int refused = 0;
        device.FailOpen = path =>
        {
            bool refuse = path.StartsWith("tier_", StringComparison.Ordinal);
            refused += refuse ? 1 : 0;
            return refuse;
        };

        // Two changed pages, one more than the budget keeps, so one of them is to be evicted once the commit is done.
        LogSequenceNumber committed = db.ExecuteTransaction(static tx =>
        {
            _ = tx.Update(Item(1UL, "changed", 80_000L));
            _ = tx.Update(Item(300UL, "changed too", 80_001L));
        });

        Assert.True(refused > 0);
        Assert.Equal(before.Value + 1UL, committed.Value);
    }

    [Fact]
    public async Task ExecuteAsync_WhenOneTransactionOfBatchFailsAtCommit_DeliversTheOthers()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using TaskManager taskManager = new();
        using DatabaseDataSource db = OpenSeeded(device, encrypted: false, budget: 1L);
        List<ulong> delivered = [];
        int observed = 0;
        db.SetCommitObserver((_, _) => observed++);
        using IDisposable subscription = db.Subscriptions.Subscribe<UndoItemRow>((_, changes) =>
        {
            foreach (RowChange<UndoItemRow> change in changes)
            {
                delivered.Add(change.Row.Id);
            }
        });

        await using (DatabasePartition partition = new(db, taskManager))
        {
            using ManualResetEventSlim entered = new(false);
            using ManualResetEventSlim release = new(false);
            Task<LogSequenceNumber> gate = partition.ExecuteAsync(_ =>
            {
                entered.Set();
                release.Wait();
            }).AsTask();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            Task<LogSequenceNumber> first = partition.ExecuteAsync(static tx => { _ = tx.Insert(Item(7_001UL, "first", 70_001L)); }).AsTask();
            Task<LogSequenceNumber> failing = partition.ExecuteAsync(tx => UpdateThenFailFirstSwapRead(tx, device)).AsTask();
            Task<LogSequenceNumber> last = partition.ExecuteAsync(static tx => { _ = tx.Insert(Item(7_002UL, "last", 70_002L)); }).AsTask();
            release.Set();

            _ = await gate;
            _ = await first;
            _ = await Assert.ThrowsAsync<IOException>(() => failing);
            _ = await last;
        }

        Assert.Equal([7_001UL, 7_002UL], delivered);
        Assert.Equal(2, observed);
        Assert.True(db.Read(static snap => snap.TryFindByKey<ulong, UndoItemRow>(1UL, out UndoItemRow row) && row.Code == "c1"));
    }

    private static void UpdateThenFailFirstSwapRead(DatabaseTransaction tx, FaultyStorageDevice device)
    {
        _ = tx.Update(Item(1UL, "changed", 80_000L));

        // Walks every page, which evicts the changed one to the swap file.
        Assert.Equal(0, tx.Table<ulong, UndoItemRow>().ExecuteDelete(static (in UndoItemRow row) => row.Rank < 0L));
        bool failed = false;
        device.FailReads = path =>
        {
            bool fail = !failed && path.StartsWith("tier_", StringComparison.Ordinal);
            failed |= fail;
            return fail;
        };
    }

    private static DatabaseDataSource OpenProbes(InMemoryStorageDevice device)
        => new DatabaseDataSourceBuilder().UseStorageDevice(device).RegisterTable<UndoProbeRow>().Build();

    private static void ChangeProbe(DatabaseTransaction tx, string change)
    {
        switch (change)
        {
            case "insert":
                _ = tx.Insert(new UndoProbeRow { Id = 2UL, Mark = 20L, Other = 2L });
                break;
            case "update":
                _ = tx.Update(new UndoProbeRow { Id = 1UL, Mark = 30L, Other = 3L });
                break;
            default:
                Assert.True(tx.Table<ulong, UndoProbeRow>().Delete(1UL));
                break;
        }
    }

    private static void AssertOnlyFirstProbe(DatabaseDataSource db)
        => db.Read(static snap =>
        {
            ReadTableSet<ulong, UndoProbeRow> probes = snap.Table<ulong, UndoProbeRow>();
            UndoProbeRow row = Assert.Single(probes.AsQuery().ToList());
            Assert.Equal((1UL, 10L, 1L), (row.Id, row.Mark, row.Other));
        });

    private static void Apply(DatabaseTransaction tx, string load)
    {
        TableSet<ulong, UndoItemRow> items = tx.Table<ulong, UndoItemRow>();
        switch (load)
        {
            case "update":
                for (ulong id = 5UL; id < 400UL; id += 70UL)
                {
                    _ = items.Update(Item(id, "u" + id, 10_000L + (long)id));
                }

                break;
            case "mixed":
                _ = items.Delete(20UL);
                _ = items.Delete(310UL);
                _ = items.Update(Item(150UL, "c150", 20_000L));
                _ = items.Insert(Item(1_000UL, "c20", 20L));
                _ = items.Insert(Item(1_001UL, "m1", 30_001L));
                items.Upsert(Item(240UL, "m2", 240L));
                break;
            case "replace":
                for (ulong id = 7UL; id < 400UL; id += 90UL)
                {
                    _ = items.Delete(id);
                    _ = items.Insert(Item(id, "r" + id, (long)id));
                }

                break;
            case "insert-delete":
                for (ulong id = 2_000UL; id < 2_003UL; id++)
                {
                    _ = items.Insert(Item(id, "i" + id, (long)id));
                }

                _ = items.Delete(2_001UL);
                _ = items.Insert(Item(2_001UL, "again", 2_001L));
                break;
            case "cascade":
                _ = items.Delete(2UL);
                _ = items.Delete(390UL);
                _ = tx.Table<ulong, UndoPartRow>().Insert(new UndoPartRow { Id = 5_000UL, ItemId = 3UL, Label = "p2" });
                break;
            case "swap":
                _ = items.Update(Item(30UL, "tmp", 90_000L));
                _ = items.Update(Item(330UL, "c30", 30L));
                _ = items.Update(Item(30UL, "c330", 330L));
                break;
            case "bulk-delete":
                _ = items.ExecuteDeleteByRange(UndoItemRow.IndexByRank, 100L, 180L);
                break;
            case "late-row":
                // Written after the checkpoint, so its key is known to memory only.
                _ = items.Delete(401UL);
                _ = items.Insert(Item(401UL, "c401", 99_001L));
                _ = items.Update(Item(200UL, "late", 401L));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(load), load, null);
        }
    }

    private static UndoItemRow Item(ulong id, string code, long rank)
        => new() { Id = id, Code = code, Rank = rank, Group = (long)(id % 10UL), Payload = [(byte)id, (byte)rank] };

    private static void FailReadsAfter(FaultyStorageDevice device, string prefix, int allowed)
    {
        int reads = 0;
        device.FailReads = path => path.StartsWith(prefix, StringComparison.Ordinal) && ++reads > allowed;
    }

    /// <summary>Writes out every row and checks that each index finds exactly the rows the table holds.</summary>
    private static string Dump(DatabaseDataSource db)
        => db.Read(static snap =>
        {
            StringBuilder text = new();
            ReadTableSet<ulong, UndoItemRow> items = snap.Table<ulong, UndoItemRow>();
            ReadTableSet<ulong, UndoPartRow> parts = snap.Table<ulong, UndoPartRow>();
            List<UndoItemRow> rows = [.. items.AsQuery().ToList().OrderBy(static r => r.Id)];
            List<UndoPartRow> partRows = [.. parts.AsQuery().ToList().OrderBy(static r => r.Id)];
            Assert.Equal(rows.Count, items.Count);
            Assert.Equal(partRows.Count, parts.Count);
            foreach (UndoItemRow row in rows)
            {
                _ = text.Append(CultureInfo.InvariantCulture, $"{row.Id} {row.Code} {row.Rank} {row.Group} {row.Payload[0]} {row.Payload[1]}\n");
                Assert.True(items.TryFindByKey(row.Id, out UndoItemRow byKey) && byKey.Code == row.Code, $"key {row.Id}");
                Assert.True(items.TryFindByUniqueIndex(UndoItemRow.IndexByCode, row.Code, out UndoItemRow byCode), $"code {row.Code}");
                Assert.Equal(row.Id, byCode.Id);
                Assert.True(items.TryFindByUniqueIndex(UndoItemRow.IndexByRank, row.Rank, out UndoItemRow byRank), $"rank {row.Rank}");
                Assert.Equal(row.Id, byRank.Id);
            }

            foreach (UndoPartRow row in partRows)
            {
                _ = text.Append(CultureInfo.InvariantCulture, $"part {row.Id} {row.ItemId} {row.Label}\n");
                Assert.True(parts.TryFindByUniqueIndex(UndoPartRow.IndexByLabel, row.Label, out UndoPartRow byLabel) && byLabel.Id == row.Id);
                Assert.Contains(row.Id, parts.WhereIndex(UndoPartRow.IndexByItemId, row.ItemId).ToList().Select(static p => p.Id));
            }

            Assert.Equal(
                rows.Select(static r => r.Rank).Order(),
                items.WhereRange(UndoItemRow.IndexByRank, long.MinValue, long.MaxValue).ToList().Select(static r => r.Rank));
            Assert.Equal(
                rows.Select(static r => r.Id),
                items.WhereRange(UndoItemRow.IndexByGroup, long.MinValue, long.MaxValue).ToList().Select(static r => r.Id).Order());
            return text.ToString();
        });

    private static DatabaseDataSource OpenSeeded(
        FaultyStorageDevice device,
        bool encrypted,
        long budget = 0L,
        bool checkpointOnDispose = false,
        WalSyncMode mode = WalSyncMode.Buffered)
    {
        using (DatabaseDataSource db = Open(device, encrypted))
        {
            Seed(db);
            _ = db.CreateSnapshot();
        }

        DatabaseDataSource opened = Open(device, encrypted, budget, checkpointOnDispose, mode);
        if (mode == WalSyncMode.Disabled)
        {
            // Reads nothing from the device at open.
            Seed(opened);
        }

        _ = opened.ExecuteTransaction(static tx => { _ = tx.Insert(Item(401UL, "c401", 401L)); });
        return opened;
    }

    private static void Seed(DatabaseDataSource db)
        => db.ExecuteTransaction(static tx =>
        {
            for (ulong id = 1UL; id <= ItemCount; id++)
            {
                _ = tx.Insert(Item(id, "c" + id, (long)id));
                _ = tx.Insert(new UndoPartRow { Id = id, ItemId = id, Label = "p" + id });
            }
        });

    private static DatabaseDataSource Open(
        FaultyStorageDevice device,
        bool encrypted,
        long budget = 0L,
        bool checkpointOnDispose = false,
        WalSyncMode mode = WalSyncMode.Buffered)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(opts =>
            {
                opts.PageSlotCapacity = 64;
                opts.TieredMemoryBudgetBytes = budget;
                opts.MinResidentPagesPerTieredTable = 1;
                opts.CheckpointOnDispose = checkpointOnDispose;
                opts.SyncMode = mode;
            });
        if (encrypted)
        {
            byte[] key = new byte[32];
            key[0] = 1;
            _ = builder.UseEncryption(key.AsSpan());
        }

        return builder.RegisterTable<UndoItemRow>().RegisterTable<UndoPartRow>().Build();
    }
}
