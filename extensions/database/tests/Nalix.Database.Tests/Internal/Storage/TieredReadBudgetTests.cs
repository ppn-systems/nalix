// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Text.Json;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Mvcc;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Storage;

public sealed class TieredReadBudgetTests
{
    private const int Rows = 6_400;
    private const int PageSlots = 64;
    private const long Budget = 64L * 1024L;

    /// <summary>More than the resident size of one page of the test rows.</summary>
    private const long PageBytes = 16L * 1024L;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_WhenScanningMoreThanBudget_StaysNearBudgetAndReturnsEveryRow(bool checkpointed)
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, Budget, checkpointed);

        (int count, long peak) = db.Read(db, static (snap, source) =>
        {
            int seen = 0;
            long max = 0L;
            foreach (RegTieredLogRow row in snap.Scan<RegTieredLogRow>())
            {
                Assert.Equal(Text(row.Id), row.Payload);
                seen++;
                max = Math.Max(max, source.TieredResidentBytes);
            }

            return (seen, max);
        });

        Assert.Equal(Rows, count);
        Assert.True(peak <= Budget + PageBytes, $"Resident memory reached {peak} bytes.");
    }

    [Fact]
    public void Read_WhenScanningMoreThanBudget_LoadsEachPageOnce()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, Budget, checkpointed: false);
        long before = ReadSwapReads(db);

        int count = ScanAll(db);

        Assert.Equal(Rows, count);
        Assert.InRange(ReadSwapReads(db) - before, 1L, Rows / PageSlots);
    }

    [Fact]
    public void Read_WhenLookingUpSingleRows_StaysNearBudget()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, Budget, checkpointed: true);

        for (ulong id = 1UL; id <= Rows; id += 7UL)
        {
            Assert.True(db.Read(id, static (snap, key) => snap.TryFindByKey<ulong, RegTieredLogRow>(key, out RegTieredLogRow row) && row.Payload == Text(key)));
            Assert.True(db.TieredResidentBytes <= Budget + PageBytes, $"Resident memory reached {db.TieredResidentBytes} bytes.");
        }
    }

    [Fact]
    public void Read_WhenOneRowPerPageIsNeeded_DecodesOnlyThatRow()
    {
        const int TextLength = 4_000;
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, Budget, checkpointed: true, textLength: TextLength);
        ReadOneRowPerPage();
        long before = GC.GetAllocatedBytesForCurrentThread();

        ReadOneRowPerPage();

        // Without the other rows of each page, whose strings would take 64 times as much.
        long pages = Rows / PageSlots;
        long perPage = (GC.GetAllocatedBytesForCurrentThread() - before) / pages;
        Assert.InRange(perPage, TextLength * sizeof(char), TextLength * sizeof(char) * 4L);

        void ReadOneRowPerPage()
        {
            for (ulong id = 5UL; id <= Rows; id += PageSlots)
            {
                Assert.True(db.Read(id, static (snap, key) =>
                    snap.TryFindByKey<ulong, RegTieredLogRow>(key, out RegTieredLogRow row) && row.Payload.Length == TextLength));
            }
        }
    }

    [Fact]
    public void Update_WhenPageIsPartlyRead_KeepsItsOtherRows()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, budgetBytes: 0L, checkpointed: true);
        _ = db.EvictColdPages();
        Assert.True(db.Read(static snap => snap.TryFindByKey<ulong, RegTieredLogRow>(3UL, out _)));

        db.ExecuteTransaction(static tx =>
        {
            _ = tx.Table<ulong, RegTieredLogRow>().Update(new RegTieredLogRow { Id = 7UL, Payload = "changed" });
            _ = tx.Table<ulong, RegTieredLogRow>().Delete(9UL);
        });
        _ = db.EvictColdPages();

        db.Read(static snap =>
        {
            for (ulong id = 1UL; id <= Rows; id++)
            {
                Assert.Equal(id != 9UL, snap.TryFindByKey<ulong, RegTieredLogRow>(id, out RegTieredLogRow row));
                Assert.Equal(id == 7UL ? "changed" : id == 9UL ? null : Text(id), row.Payload);
            }

            return true;
        });
    }

    [Fact]
    public void Read_WhenKeptPagesExceedBudget_KeepsHotIndexBlocksLoaded()
    {
        using InMemoryStorageDevice inner = new();
        FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = OpenSeeded(device, budgetBytes: 160L * 1024L, checkpointed: true, pageSlots: 1024);
        ulong[] hotIds = [1UL, 2_000UL, 4_000UL];
        LookUp(rounds: 1);
        Assert.True(db.TieredResidentBytes > 160L * 1024L);
        int before = device.ReadCount;

        LookUp(rounds: 100);

        Assert.Equal(before, device.ReadCount);

        void LookUp(int rounds)
        {
            for (int i = 0; i < rounds * hotIds.Length; i++)
            {
                Assert.True(db.Read(hotIds[i % hotIds.Length], static (snap, key) => snap.TryFindByKey<ulong, RegTieredLogRow>(key, out _)));
            }
        }
    }

    [Fact]
    public void Read_WhenOtherTableWasUsedMoreBefore_KeepsPagesInUseLoaded()
    {
        const int HotPages = 12;
        const int ColdPages = 60;
        const ulong ColdRows = ColdPages * PageSlots;
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static options =>
            {
                options.PageSlotCapacity = PageSlots;
                options.TieredMemoryBudgetBytes = 4L * Budget;
                options.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<ulong, RegTieredLogRow>()
            .RegisterTable<ulong, UndoItemRow>()
            .Build();
        _ = db.ExecuteTransaction(static tx =>
        {
            for (ulong id = 1UL; id <= ColdRows; id++)
            {
                _ = tx.Table<ulong, RegTieredLogRow>().Insert(new RegTieredLogRow { Payload = Text(id) });
                _ = tx.Table<ulong, UndoItemRow>().Insert(new UndoItemRow { Id = id, Code = Text(id), Rank = (long)id, Payload = [] });
            }
        });
        for (int i = 0; i < 50 * ColdPages; i++)
        {
            Assert.True(Find<RegTieredLogRow>(db, i % ColdPages));
        }

        UseHotPages(rounds: 1);
        long before = ReadSwapReads(db);
        UseHotPages(rounds: 50);

        Assert.InRange(ReadSwapReads(db) - before, 0L, HotPages);

        void UseHotPages(int rounds)
        {
            for (int i = 0; i < rounds * HotPages; i++)
            {
                Assert.True(Find<UndoItemRow>(db, i % HotPages));
            }
        }
    }

    [Fact]
    public void Read_WhenSwapFileCannotBeOpened_ReturnsEveryRow()
    {
        using InMemoryStorageDevice inner = new();
        FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = OpenSeeded(device, budgetBytes: 0L, checkpointed: true);
        _ = db.EvictColdPages(0L);
        _ = db.ExecuteTransaction(static tx => tx.Table<ulong, RegTieredLogRow>().Update(new RegTieredLogRow { Id = 1UL, Payload = Text(1UL) }), out _);
        db.Options.TieredMemoryBudgetBytes = Budget;
        device.FailOpen = static name => name.EndsWith(".swp", StringComparison.Ordinal);

        Assert.Equal(Rows, ScanAll(db));
    }

    [Fact]
    public async Task Read_WhenManyReadersAndCapturesShareTinyBudget_ReturnsCorrectRows()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, budgetBytes: 1L, checkpointed: false);
        using Barrier start = new(4);
        Task[] readers = new Task[4];

        for (int r = 0; r < readers.Length; r++)
        {
            bool capture = r == 0;
            readers[r] = Task.Run(() =>
            {
                start.SignalAndWait();
                for (int round = 0; round < 10; round++)
                {
                    Assert.Equal(Rows, capture ? ScanCaptured(db) : ScanAll(db));
                }
            });
        }

        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Read_WhenReadersStandOnDifferentPages_KeepsThosePagesLoaded()
    {
        const int Readers = 6;
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, budgetBytes: 1L, checkpointed: false);
        long before = ReadSwapReads(db);
        using Barrier step = new(Readers);
        Task[] readers = new Task[Readers];

        for (int r = 0; r < Readers; r++)
        {
            ulong firstId = ((ulong)r * PageSlots) + 1UL;
            readers[r] = Task.Factory.StartNew(
                () => db.Read(snap =>
                {
                    for (ulong id = firstId; id < firstId + PageSlots; id++)
                    {
                        Assert.True(step.SignalAndWait(TimeSpan.FromSeconds(30)));
                        Assert.True(snap.TryFindByKey<ulong, RegTieredLogRow>(id, out _));
                    }
                }),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(Readers, ReadSwapReads(db) - before);
    }

    [Fact]
    public void TryEvict_WhenReadersAreActive_KeepsTheirArrayOutOfThePool()
    {
        using InMemoryStorageDevice device = new();
        using ReaderWriterLockSlim stateLock = new();
        TieredStorageManager manager = new(device, new DatabaseOptions(), [], stateLock, TimeProvider.System);
        TieredPageBacking<RegTieredLogRow> backing = new(manager, RegTieredLogRow.Schema.Id, PageSlots, compress: false, static (_, cause) => cause);
        using DataPage<RegTieredLogRow> page = new(0U, PageSlots, backing);
        Assert.True(page.TryAllocateSlot(out ushort slot, out ushort generation));
        page.SetRowUnchecked(slot, new RegTieredLogRow { Id = 7UL, Payload = "kept" });
        ref readonly RegTieredLogRow held = ref page.GetRowReadOnlyRef(slot, generation);

        Assert.True(page.TryEvict(hasActiveReaders: true));
        RegTieredLogRow[] rented = ArrayPool<RegTieredLogRow>.Shared.Rent(PageSlots);
        try
        {
            Array.Fill(rented, new RegTieredLogRow { Id = 9UL, Payload = "other" });

            Assert.Equal("kept", held.Payload);
            Assert.True(page.TryGetRow(slot, generation, out RegTieredLogRow reloaded));
            Assert.Equal("kept", reloaded.Payload);
        }
        finally
        {
            ArrayPool<RegTieredLogRow>.Shared.Return(rented, clearArray: true);
        }
    }

    [Fact]
    public void ExecuteTransaction_WhenItOnlyReads_ReturnsToBudget()
    {
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = OpenSeeded(device, Budget, checkpointed: true);

        int count = db.ExecuteTransaction(static tx =>
        {
            int seen = 0;
            foreach (RegTieredLogRow row in tx.Table<ulong, RegTieredLogRow>().Scan())
            {
                seen++;
            }

            return seen;
        }, out _);

        Assert.Equal(Rows, count);
        Assert.True(db.TieredResidentBytes <= Budget, $"Resident memory stayed at {db.TieredResidentBytes} bytes.");
    }

    private static DatabaseDataSource OpenSeeded(IStorageDevice device, long budgetBytes, bool checkpointed, int pageSlots = PageSlots, int textLength = 0)
    {
        DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(options =>
            {
                options.PageSlotCapacity = pageSlots;
                options.TieredMemoryBudgetBytes = budgetBytes;
                options.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<ulong, RegTieredLogRow>()
            .Build();
        for (int from = 1; from <= Rows; from += PageSlots)
        {
            _ = db.ExecuteTransaction((from, textLength), static (tx, state) =>
            {
                for (int i = state.from; i < state.from + PageSlots; i++)
                {
                    _ = tx.Table<ulong, RegTieredLogRow>().Insert(new RegTieredLogRow { Payload = Text((ulong)i).PadRight(state.textLength) });
                }
            });
        }

        if (checkpointed)
        {
            _ = db.CreateSnapshot();
        }

        return db;
    }

    private static string Text(ulong id) => $"message number {id}";

    private static int ScanAll(DatabaseDataSource db)
        => db.Read(static snap =>
        {
            int seen = 0;
            foreach (RegTieredLogRow row in snap.Scan<RegTieredLogRow>())
            {
                Assert.Equal(Text(row.Id), row.Payload);
                seen++;
            }

            return seen;
        });

    private static int ScanCaptured(DatabaseDataSource db)
    {
        using MvccSnapshot captured = db.CaptureMvccSnapshot();
        int seen = 0;
        foreach (RegTieredLogRow row in captured.Scan<RegTieredLogRow>())
        {
            Assert.Equal(Text(row.Id), row.Payload);
            seen++;
        }

        return seen;
    }

    private static bool Find<TRow>(DatabaseDataSource db, int page)
        where TRow : struct, IKeyedTableRow<TRow, ulong>
        => db.Read(((ulong)page * PageSlots) + 1UL, static (snap, key) => snap.TryFindByKey<ulong, TRow>(key, out _));

    private static long ReadSwapReads(DatabaseDataSource db)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            db.WriteReportData(writer);
        }

        using JsonDocument report = JsonDocument.Parse(buffer.WrittenMemory);
        return report.RootElement.GetProperty("tiered").GetProperty("swapReads").GetInt64();
    }
}
