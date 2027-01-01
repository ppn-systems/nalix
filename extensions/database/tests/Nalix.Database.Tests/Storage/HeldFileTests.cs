// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Storage;

/// <summary>Covers files that another program, such as a virus scanner on Windows, holds open.</summary>
public sealed class HeldFileTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_LeftoverScratchFilesHeld_OpensAndDeletesThemLater(bool encrypted)
    {
        string[] leftovers = ["tier_swap.swp", "snap_00000000000000000099.tmp", "spool_1.tmp"];
        using WalTestStore store = new(encrypted);
        using (DatabaseDataSource db = store.Open())
        {
            WalTestStore.Insert(db, 1UL, 5UL);
        }

        foreach (string name in leftovers)
        {
            store.Write(name, [1, 2, 3]);
        }

        store.Device.HeldFiles = leftovers.Contains;
        using (DatabaseDataSource db = store.Open())
        {
            Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
            _ = db.CreateSnapshot();
        }

        Assert.All(leftovers, name => Assert.Contains(name, store.Files));
        store.Device.HeldFiles = null;
        store.Open().Dispose();
        Assert.All(leftovers, name => Assert.DoesNotContain(name, store.Files));
    }

    [Fact]
    public void EvictColdPages_SwapFileHeld_UsesAnotherName()
    {
        using InMemoryStorage files = new();
        files.Write("tier_swap.swp", 100);
        files.Device.HeldFiles = static name => name == "tier_swap.swp";
        using DatabaseDataSource db = OpenTiered(files.Device);
        SeedTiered(db);

        Assert.True(db.EvictColdPages() > 0);

        Assert.Contains("tier_swap2.swp", files.Names);
        Assert.Equal(640, CountTiered(db));
    }

    [Fact]
    public void CreateSnapshot_OldFilesHeld_SucceedsAndDeletesThemLater()
    {
        using WalTestStore store = new(encrypted: false);
        using DatabaseDataSource db = store.Open(static options => options.RetainedSnapshotCount = 1);
        WalTestStore.Insert(db, 1UL, 200UL);
        _ = db.CreateSnapshot(pruneWalSegments: false);
        string[] old = [.. store.Files];
        Assert.True(store.LogFiles.Length > 2);
        string heldLog = store.LogFiles[1];
        WalTestStore.Insert(db, 201UL);

        store.Device.HeldFiles = name => name == heldLog || name.EndsWith("200.dat", StringComparison.Ordinal);
        Assert.Equal(201UL, db.CreateSnapshot().Value);

        // The log that is left has no gap, so the store opens, and it can still be written.
        Assert.Equal(heldLog, store.LogFiles[0]);
        WalTestStore.Insert(db, 202UL, 210UL);
        using (WalTestStore copy = store.Clone())
        using (DatabaseDataSource reopened = copy.Open())
        {
            Assert.Equal(WalTestStore.Ids(210UL), WalTestStore.ReadIds(reopened));
        }

        store.Device.HeldFiles = null;
        _ = db.CreateSnapshot();
        Assert.All(old, name => Assert.DoesNotContain(name, store.Files));
        Assert.Equal(WalTestStore.Ids(210UL), WalTestStore.ReadIds(db));
    }

    [Theory]
    [InlineData(".seg")]
    [InlineData(".dat")]
    [InlineData(".tmp")]
    public void CreateSnapshot_PurgeWithOldFileHeld_ThrowsUntilItIsGone(string extension)
    {
        using WalTestStore store = new(encrypted: false);
        using DatabaseDataSource db = store.Open();
        WalTestStore.Insert(db, 1UL, 5UL);
        _ = db.CreateSnapshot(pruneWalSegments: false);
        store.Write("snap_00000000000000000099.tmp", [1, 2, 3]);
        WalTestStore.Insert(db, 6UL);
        string held = store.Files.First(name => name.EndsWith(extension, StringComparison.Ordinal));

        store.Device.HeldFiles = name => name == held;
        _ = Assert.Throws<IOException>(() => db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true));
        Assert.Contains(held, store.Files);

        store.Device.HeldFiles = null;
        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        Assert.Equal(["snap_00000000000000000006.dat"], store.Files);
        Assert.Equal(WalTestStore.Ids(6UL), WalTestStore.ReadIds(db));
    }

    [Fact]
    public void CreateSnapshot_PurgeWithSwapFileHeld_ThrowsUntilItIsGone()
    {
        using InMemoryStorage files = new();
        using DatabaseDataSource db = OpenTiered(files.Device);
        SeedTiered(db);
        _ = db.EvictColdPages();

        files.Device.HeldFiles = static name => name == "tier_swap.swp";
        _ = Assert.Throws<IOException>(() => db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true));
        Assert.Equal(640, CountTiered(db));

        files.Device.HeldFiles = null;
        _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
        Assert.DoesNotContain("tier_swap.swp", files.Names);
        Assert.Equal(640, CountTiered(db));
    }

    private static DatabaseDataSource OpenTiered(IStorageDevice device)
        => new DatabaseDataSourceBuilder()
            .Configure(static options =>
            {
                options.PageSlotCapacity = 64;
                options.MinResidentPagesPerTieredTable = 1;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, RegTieredLogRow>()
            .Build();

    private static void SeedTiered(DatabaseDataSource db)
        => _ = db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, RegTieredLogRow> table = tx.Table<ulong, RegTieredLogRow>();
            for (int i = 0; i < 640; i++)
            {
                _ = table.Insert(new RegTieredLogRow { Payload = "row" });
            }
        });

    private static int CountTiered(DatabaseDataSource db)
        => db.Read(static snap =>
        {
            int count = 0;
            foreach (RegTieredLogRow row in snap.Scan<ulong, RegTieredLogRow>())
            {
                Assert.Equal("row", row.Payload);
                count++;
            }

            return count;
        });

    private sealed class InMemoryStorage : IDisposable
    {
        private readonly Database.Storage.InMemoryStorageDevice _files = new();

        public InMemoryStorage() => this.Device = new FaultyStorageDevice(_files);

        public FaultyStorageDevice Device { get; }

        public IReadOnlyList<string> Names => _files.ListFiles();

        public void Write(string name, int length)
        {
            using IStorageFile file = _files.OpenFile(name, writable: true);
            file.WriteAt(0L, new byte[length]);
        }

        public void Dispose() => _files.Dispose();
    }
}
