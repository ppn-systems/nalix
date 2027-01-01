// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests.Internal.Storage;

/// <summary>
/// A write to the swap file that fails or is cut off costs no row, and does not stop later evictions, a purge or a key rotation.
/// </summary>
public sealed class TieredSwapFailureTests
{
    private const int PageRows = 64;
    private const int Rows = PageRows * 10;
    private const int Plain = 0;
    private static readonly TableId s_table = new(7U);

    [Theory]
    [InlineData(Plain)]
    [InlineData(4096)]
    [InlineData(16384)]
    public void EvictColdPages_AfterTornSwapWrite_KeepsEveryRowAndEvictsAgain(int cipherPageSize)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, cipherPageSize);
        Seed(db, Rows);
        _ = db.EvictColdPages(0L);
        long evictedBytes = db.TieredResidentBytes;

        for (int round = 1; round <= 4; round++)
        {
            string text = "round " + round;
            Update(db, text);

            // Every page already has a place in the file, and the first one is only half overwritten.
            device.TearWrites = IsSwap;
            _ = Assert.Throws<IOException>(() => db.EvictColdPages(0L));
            device.TearWrites = null;
            AssertRows(db, Rows, text);

            Update(db, text);
            Assert.True(db.EvictColdPages(0L) > 0);
            Assert.True(db.TieredResidentBytes <= evictedBytes * 2, $"{db.TieredResidentBytes} bytes stay in memory.");
            AssertRows(db, Rows, text);
        }

        if (cipherPageSize != Plain)
        {
            db.RotateEncryptionKey(Key(2), reencryptFiles: true);
            AssertRows(db, Rows, "round 4");
        }

        _ = db.EvictColdPages(0L);
        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        Assert.DoesNotContain(inner.ListFiles(), IsSwap);
        AssertRows(db, Rows, "round 4");
    }

    [Theory]
    [InlineData(Plain)]
    [InlineData(4096)]
    public void EvictColdPages_WhenDiskIsFull_StillDropsPagesThatNeedNoWrite(int cipherPageSize)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, cipherPageSize);
        Seed(db, Rows);
        _ = db.CreateSnapshot();
        _ = db.EvictColdPages(0L);

        // The changed page is the coldest, so it is tried first.
        _ = db.ExecuteTransaction(static tx => tx.Table<ulong, RegTieredLogRow>().Update(new RegTieredLogRow { Id = 1UL, Payload = "changed" }));
        AssertRows(db, Rows, "row", firstId: 2UL + PageRows);
        long before = db.TieredResidentBytes;
        device.FreeBytes = 0L;
        _ = Assert.Throws<IOException>(() => db.EvictColdPages(0L));
        device.FreeBytes = null;

        Assert.True(db.TieredResidentBytes < before / 2L, $"{db.TieredResidentBytes} of {before} bytes stay in memory.");
        AssertRows(db, Rows, "row", firstId: 2UL);
        Assert.True(db.EvictColdPages(0L) > 0);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(16384)]
    public void RotateEncryptionKey_AfterSwapFileCouldNotBeCreated_ReencryptsTheStore(int cipherPageSize)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using (DatabaseDataSource db = Open(device, cipherPageSize))
        {
            Seed(db, Rows);
            device.FreeBytes = 50L;
            _ = Assert.Throws<IOException>(() => db.EvictColdPages(0L));
            device.FreeBytes = null;
            Assert.Contains(inner.ListFiles(), IsSwap);

            db.RotateEncryptionKey(Key(2), reencryptFiles: true);
            AssertRows(db, Rows, "row");
        }

        using DatabaseDataSource reopened = Open(device, cipherPageSize, key: 2);
        AssertRows(reopened, Rows, "row");
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(16384)]
    public void RotateEncryptionKey_AfterSwapHeaderWasTorn_KeepsEvictedPagesReadable(int cipherPageSize)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, cipherPageSize);
        Seed(db, Rows);
        _ = db.EvictColdPages(0L);
        Seed(db, PageRows * 3);

        // A new page is appended: the first write is the page, the second the header with the new length.
        int writes = 0;
        device.TearWrites = path => IsSwap(path) && ++writes == 2;
        _ = Assert.Throws<IOException>(() => db.EvictColdPages(0L));
        device.TearWrites = null;

        for (byte key = 2; key < 5; key++)
        {
            db.RotateEncryptionKey(Key(key), reencryptFiles: true);
            AssertRows(db, Rows + (PageRows * 3), "row");
            _ = db.EvictColdPages(0L);
            AssertRows(db, Rows + (PageRows * 3), "row");
        }
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(16384)]
    public void RotateEncryptionKey_WhenDiskIsFull_LeavesTheStoreUsableAndSucceedsOnRetry(int cipherPageSize)
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, cipherPageSize);
        Seed(db, Rows);
        _ = db.EvictColdPages(0L);
        for (long free = 0L; free < 400_000L; free += 20_000L)
        {
            device.FreeBytes = free;
            Exception? failure = Record.Exception(() => db.RotateEncryptionKey(Key(2), reencryptFiles: true));
            device.FreeBytes = null;
            AssertRows(db, Rows, "row");
            _ = db.EvictColdPages(0L);
            if (failure is null)
            {
                Assert.True(free > 0L);
                return;
            }

            _ = Assert.IsType<IOException>(failure);
        }

        Assert.Fail("The rotation never succeeded.");
    }

    [Fact]
    public void RotateEncryptionKey_AfterUnfinishedSnapshotCouldNotBeDeleted_ReencryptsTheStore()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        using DatabaseDataSource db = Open(device, cipherPageSize: 4096);
        Seed(db, Rows);
        db.FlushWal();
        device.FreeBytes = 50L;
        device.FailDeletes = true;
        _ = Assert.Throws<IOException>(() => db.CreateSnapshot());
        device.FreeBytes = null;
        device.FailDeletes = false;
        Assert.Contains(inner.ListFiles(), static path => path.StartsWith("snap_", StringComparison.Ordinal));

        db.RotateEncryptionKey(Key(2), reencryptFiles: true);

        AssertRows(db, Rows, "row");
    }

    [Fact]
    public void Open_WhenProcessEndedAfterRotation_DeletesEverySwapFile()
    {
        using InMemoryStorageDevice inner = new();
        foreach (string name in new[] { TieredSwapFile.FileName, "tier_swap2.swp" })
        {
            using IStorageFile file = inner.OpenFile(name, writable: true);
            file.WriteAt(0L, new byte[100]);
        }

        using DatabaseDataSource db = Open(inner, Plain);

        Assert.DoesNotContain(inner.ListFiles(), IsSwap);
    }

    [Fact]
    public void Write_WhenOverwritingASlotFails_UsesAnotherPlaceForTheNextWrite()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        TieredSwapFile swap = new(device);
        swap.Write(s_table, 1U, new byte[] { 1 });
        swap.Write(s_table, 2U, new byte[] { 2 });
        device.TearWrites = IsSwap;
        _ = Assert.Throws<IOException>(() => swap.Write(s_table, 1U, new byte[] { 3 }));
        device.TearWrites = null;

        swap.Write(s_table, 1U, new byte[] { 4 });
        swap.Write(s_table, 3U, new byte[] { 5 });

        Assert.Equal(4L * 4096L, SwapLength(inner));
        Assert.Equal(4, ReadFirstByte(swap, 1U));
        Assert.Equal(2, ReadFirstByte(swap, 2U));
        Assert.Equal(5, ReadFirstByte(swap, 3U));
    }

    [Fact]
    public void Write_WhenDiskStaysFull_DoesNotUseUpSpaceWithEachAttempt()
    {
        using InMemoryStorageDevice inner = new();
        using FaultyStorageDevice device = new(inner);
        TieredSwapFile swap = new(device);
        swap.Write(s_table, 1U, new byte[] { 1 });
        for (int i = 0; i < 10; i++)
        {
            device.FreeBytes = 100L;
            _ = Assert.Throws<IOException>(() => swap.Write(s_table, 2U, new byte[6000]));
        }

        device.FreeBytes = null;
        swap.Write(s_table, 2U, new byte[] { 2 });

        Assert.Equal(2L * 4096L, SwapLength(inner));
        Assert.Equal(2, ReadFirstByte(swap, 2U));
    }

    private static bool IsSwap(string path) => path.StartsWith("tier_", StringComparison.Ordinal);

    private static Bytes32 Key(byte value)
    {
        byte[] key = new byte[32];
        Array.Fill(key, value);
        return new Bytes32(key);
    }

    private static DatabaseDataSource Open(IStorageDevice device, int cipherPageSize, byte key = 1)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static options =>
            {
                options.PageSlotCapacity = PageRows;
                options.MinResidentPagesPerTieredTable = 1;
                options.SyncMode = WalSyncMode.Buffered;
            })
            .RegisterTable<ulong, RegTieredLogRow>();
        return (cipherPageSize == Plain ? builder : builder.UseEncryption(Key(key), options => options.PageSize = cipherPageSize)).Build();
    }

    private static void Seed(DatabaseDataSource db, int count)
        => _ = db.ExecuteTransaction(count, static (tx, n) =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (int i = 0; i < n; i++)
            {
                _ = table.Insert(new RegTieredLogRow { Payload = "row" });
            }
        });

    private static void Update(DatabaseDataSource db, string text)
        => _ = db.ExecuteTransaction(text, static (tx, payload) =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (ulong id = 1UL; id <= Rows; id++)
            {
                Assert.True(table.Update(new RegTieredLogRow { Id = id, Payload = payload }));
            }
        });

    private static void AssertRows(DatabaseDataSource db, int count, string payload, ulong firstId = 1UL)
        => db.Read(snap =>
        {
            for (ulong id = firstId; id <= (ulong)count; id++)
            {
                Assert.True(snap.TryFindByKey(id, out RegTieredLogRow row), $"row {id} is missing");
                Assert.Equal(payload, row.Payload);
            }
        });

    private static byte ReadFirstByte(TieredSwapFile swap, uint pageId)
    {
        byte[] rented = swap.RentRead(s_table, pageId, out _);
        byte first = rented[0];
        BufferLease.ByteArrayPool.Return(rented);
        return first;
    }

    private static long SwapLength(InMemoryStorageDevice device)
    {
        using IStorageFile file = device.OpenFile(TieredSwapFile.FileName, writable: false);
        return file.Length;
    }
}
