// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Wal;

/// <summary>
/// The <c>.idx</c> file only speeds up opening: no failure in it may fail a commit that is in the log.
/// </summary>
public sealed class SegmentIndexFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteTransaction_AfterAnIndexWriteWasTorn_KeepsCommittingAndRepairsTheIndex(bool encrypted)
    {
        using WalTestStore store = new(encrypted);
        using (DatabaseDataSource db = store.Open())
        {
            WalTestStore.Insert(db, 1UL, 3UL);
            store.Device.TearWrites = static name => name.EndsWith(".idx", StringComparison.Ordinal);
            WalTestStore.Insert(db, 4UL, 6UL);
            db.FlushWal();

            store.Device.TearWrites = null;
            WalTestStore.Insert(db, 7UL, 9UL);
        }

        // The whole index was written again: a store without that defect writes the same entries.
        using WalTestStore reference = new(encrypted);
        using (DatabaseDataSource db = reference.Open())
        {
            WalTestStore.Insert(db, 1UL, 9UL);
        }

        string index = Path.ChangeExtension(WalTestStore.SegmentName(1UL), ".idx");
        Assert.Equal(reference.Read(index).Length, store.Read(index).Length);
        if (!encrypted)
        {
            Assert.Equal(reference.Read(index), store.Read(index));
        }

        using DatabaseDataSource reopened = store.Open();
        Assert.Equal(WalTestStore.Ids(9UL), WalTestStore.ReadIds(reopened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenACutLeftOnlyTheFirstBytesOfTheIndex_RecoversEveryCommit(bool encrypted)
    {
        using WalTestStore seed = new(encrypted);
        using (DatabaseDataSource db = seed.Open())
        {
            WalTestStore.Insert(db, 1UL, 5UL);
        }

        string index = Path.ChangeExtension(WalTestStore.SegmentName(1UL), ".idx");
        for (int kept = 0; kept <= 40; kept++)
        {
            using WalTestStore store = seed.Clone();
            byte[] bytes = store.Read(index);
            bytes.AsSpan(kept).Clear();
            store.Write(index, bytes);

            using DatabaseDataSource db = store.Open();
            Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
        }
    }
}
