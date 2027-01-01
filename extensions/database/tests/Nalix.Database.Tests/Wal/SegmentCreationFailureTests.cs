// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Concurrency;
using Nalix.Database.Tests.TestSupport;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests.Wal;

/// <summary>
/// A log segment whose creation failed (full disk) or was cut off (power loss) never makes the commits around it
/// unreadable, and a file that may have held commits is never taken for one.
/// </summary>
public sealed class SegmentCreationFailureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_AfterDiskWasFullWhileASegmentWasCreated_RecoversEveryAcknowledgedCommit(bool encrypted)
    {
        using WalTestStore seed = CreateSeed(encrypted);
        for (long free = 0L; free <= 600L; free++)
        {
            using WalTestStore store = seed.Clone();
            using (DatabaseDataSource db = store.Open())
            {
                store.Device.FreeBytes = free;
                _ = Assert.ThrowsAny<IOException>(() => WalTestStore.Insert(db, 6UL, bodyLength: 5000));

                // The next commits still fit into the old segment; the last one starts a new segment behind them.
                store.Device.FreeBytes = null;
                WalTestStore.Insert(db, 6UL, 8UL);
                WalTestStore.Insert(db, 9UL, bodyLength: 5000);
            }

            using DatabaseDataSource reopened = store.Open();
            Assert.Equal(WalTestStore.Ids(9UL), WalTestStore.ReadIds(reopened));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecuteTransaction_WhileAPartialSegmentCannotBeRemoved_FailsAndRecoversOnceItCan(bool encrypted)
    {
        using WalTestStore store = CreateSeed(encrypted);
        using (DatabaseDataSource db = store.Open())
        {
            store.Device.FreeBytes = 50L;
            store.Device.FailDeletes = true;
            _ = Assert.ThrowsAny<IOException>(() => WalTestStore.Insert(db, 6UL, bodyLength: 5000));

            // A commit accepted now would be acknowledged behind a file that the next open cannot explain.
            store.Device.FreeBytes = null;
            _ = Assert.ThrowsAny<IOException>(() => WalTestStore.Insert(db, 6UL));
            Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));

            store.Device.FailDeletes = false;
            WalTestStore.Insert(db, 6UL, 8UL);
        }

        using DatabaseDataSource reopened = store.Open();
        Assert.Equal(WalTestStore.Ids(8UL), WalTestStore.ReadIds(reopened));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayCommitsFrom_WhileARolledBackCommitIsStillInTheLog_ThrowsInsteadOfStreamingIt(bool encrypted)
    {
        using WalTestStore store = CreateSeed(encrypted);
        using TaskManager taskManager = new();
        using DatabaseDataSource db = store.Open();
        await using DatabasePartition partition = new(db, taskManager);

        store.Device.FailFlushes = true;
        store.Device.FailSetLength = true;
        _ = await Assert.ThrowsAsync<IOException>(async () =>
            await partition.ExecuteAsync(static tx => _ = tx.Insert(new IssueMsg { Id = 6UL, Body = "lost" })));

        List<ulong> streamed = [];
        _ = Assert.Throws<IOException>(() => db.ReplayCommitsFrom(LogSequenceNumber.Zero, (lsn, _, _) => streamed.Add(lsn.Value)));
        Assert.Empty(streamed);

        store.Device.FailFlushes = false;
        store.Device.FailSetLength = false;
        _ = db.ReplayCommitsFrom(LogSequenceNumber.Zero, (lsn, _, _) => streamed.Add(lsn.Value));
        Assert.Equal(WalTestStore.Ids(5UL), streamed);
    }

    [Theory]
    [InlineData(false, 0, false)]
    [InlineData(false, 10, false)]
    [InlineData(false, 60, false)]
    [InlineData(false, 60, true)]
    [InlineData(true, 0, false)]
    [InlineData(true, 10, false)]
    [InlineData(true, 95, false)]
    [InlineData(true, 95, true)]
    [InlineData(true, 200, true)]
    public void Open_WhenAPartialSegmentLiesBetweenIntactOnes_RecoversEveryCommit(bool encrypted, int length, bool zeros)
    {
        using WalTestStore store = CreateThreeSegments(encrypted);
        Assert.Equal([WalTestStore.SegmentName(1UL), WalTestStore.SegmentName(6UL), WalTestStore.SegmentName(7UL)], store.LogFiles);

        // Commits 2 to 5 follow the base of this file, so nothing can be missing where it lies.
        byte[] partial = zeros ? new byte[length] : store.Read(WalTestStore.SegmentName(6UL))[..length];
        store.Write(WalTestStore.SegmentName(5UL), partial);

        using (DatabaseRescueResult rescue = store.OpenRescue())
        {
            Assert.Equal(WalTestStore.Ids(7UL), WalTestStore.ReadIds(rescue.DataSource));
            Assert.True(rescue.Report.IsComplete);
        }

        using DatabaseDataSource db = store.Open();
        Assert.Equal(WalTestStore.Ids(7UL), WalTestStore.ReadIds(db));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Open_WhenASegmentThatHeldCommitsWasCutOrZeroed_Throws(bool encrypted, bool zeros)
    {
        using WalTestStore seed = CreateThreeSegments(encrypted);
        string middle = WalTestStore.SegmentName(6UL);
        byte[] original = seed.Read(middle);
        foreach (int length in new int[] { 0, 10, 60, 95, 192, 300, original.Length - 1 })
        {
            using WalTestStore store = seed.Clone();
            byte[] damaged = zeros ? new byte[length] : original[..length];
            store.Write(middle, damaged);

            _ = Assert.Throws<DatabaseCorruptionException>(() => store.Open().Dispose());
            Assert.Equal(damaged, store.Read(middle));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenTheStartAndTheOnlyCommitOfTheNewestSegmentAreDamaged_Throws(bool encrypted)
    {
        using WalTestStore store = CreateThreeSegments(encrypted);
        string newest = WalTestStore.SegmentName(7UL);
        byte[] bytes = store.Read(newest);
        int start = encrypted ? 192 : 0;
        bytes.AsSpan(start, 1000).Fill(0xA5);
        store.Write(newest, bytes);

        _ = Assert.Throws<DatabaseCorruptionException>(() => store.Open().Dispose());
        Assert.Equal(bytes, store.Read(newest));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenTheNewestSegmentThatHeldACommitIsAllZero_Throws(bool encrypted)
    {
        using WalTestStore store = CreateThreeSegments(encrypted);
        string newest = WalTestStore.SegmentName(7UL);
        store.Write(newest, new byte[store.Read(newest).Length]);

        _ = Assert.Throws<DatabaseCorruptionException>(() => store.Open().Dispose());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenOnlyPartsOfTheStartOfTheNewestSegmentArrived_RecoversEveryCommit(bool encrypted)
    {
        using WalTestStore seed = CreateThreeSegments(encrypted);
        int start = encrypted ? 192 : 120;
        byte[] whole = seed.Read(WalTestStore.SegmentName(1UL))[..start];
        for (int from = 0; from < start; from += 5)
        {
            for (int count = 5; from + count <= start; count += 30)
            {
                using WalTestStore store = seed.Clone();
                byte[] parts = new byte[start];
                whole.AsSpan(from, count).CopyTo(parts.AsSpan(from));
                store.Write(WalTestStore.SegmentName(8UL), parts);

                using DatabaseDataSource db = store.Open();
                Assert.Equal(WalTestStore.Ids(7UL), WalTestStore.ReadIds(db));
            }
        }
    }

    private static WalTestStore CreateSeed(bool encrypted)
    {
        WalTestStore store = new(encrypted);
        using DatabaseDataSource db = store.Open();
        WalTestStore.Insert(db, 1UL, 5UL);
        return store;
    }

    private static WalTestStore CreateThreeSegments(bool encrypted)
    {
        WalTestStore store = CreateSeed(encrypted);
        using DatabaseDataSource db = store.Open();
        WalTestStore.Insert(db, 6UL, bodyLength: 5000);
        WalTestStore.Insert(db, 7UL, bodyLength: 5000);
        return store;
    }
}
