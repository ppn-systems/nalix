// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Security;
using Nalix.Database.Options;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Wal;

/// <summary>
/// Damage in log that a snapshot covers costs nothing and never stops an open; damage in any other acknowledged commit does.
/// </summary>
public sealed class CoveredLogDamageTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenAnyByteOfAWhollyCoveredLogIsDamaged_RecoversEveryCommitAndAcceptsMore(bool encrypted)
    {
        using WalTestStore seed = CreateStore(encrypted, commits: 12UL, snapshotAt: 12UL);
        string log = Assert.Single(seed.LogFiles);
        int length = seed.Read(log).Length;
        for (int offset = 0; offset < length; offset += 3)
        {
            using WalTestStore store = seed.Clone();
            store.FlipBit(log, offset);

            using (DatabaseDataSource db = store.Open())
            {
                Assert.Equal(WalTestStore.Ids(12UL), WalTestStore.ReadIds(db));
                WalTestStore.Insert(db, 13UL, 14UL);
            }

            using DatabaseDataSource reopened = store.Open();
            Assert.Equal(WalTestStore.Ids(14UL), WalTestStore.ReadIds(reopened));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenTwoNeighbouringCoveredSegmentsAreDamaged_RecoversEveryCommit(bool encrypted)
    {
        using WalTestStore seed = CreateStore(encrypted, commits: 200UL, snapshotAt: 199UL);
        string[] logs = seed.LogFiles;
        Assert.True(logs.Length >= 4);
        foreach (int offset in new int[] { 0, 30, 100, 230, 2000 })
        {
            using WalTestStore store = seed.Clone();
            store.FlipBit(logs[0], offset);
            store.FlipBit(logs[1], offset);
            store.FlipBit(logs[2], offset);

            using DatabaseDataSource db = store.Open();
            Assert.Equal(WalTestStore.Ids(200UL), WalTestStore.ReadIds(db));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenTheActiveSegmentIsDamaged_FailsOnlyForCommitsBehindTheSnapshot(bool encrypted)
    {
        using WalTestStore seed = new(encrypted);
        string log;
        int coveredEnd;
        int lastCommit;
        using (DatabaseDataSource db = seed.Open())
        {
            WalTestStore.Insert(db, 1UL, 10UL);
            _ = db.CreateSnapshot(pruneWalSegments: false);
            log = Assert.Single(seed.LogFiles);
            coveredEnd = seed.Read(log).Length;
        }

        using (DatabaseDataSource db = seed.Open())
        {
            WalTestStore.Insert(db, 11UL, 14UL);
            lastCommit = seed.Read(log).Length;
            WalTestStore.Insert(db, 15UL);
        }

        // The index must not hide the damage from the test.
        seed.Delete(Path.ChangeExtension(log, ".idx"));
        int headers = encrypted ? 192 : 0;

        // The start of the segment describes the tables, which the commits behind the snapshot need.
        int firstCommit = encrypted
            ? headers + 4 + seed.Read(log).AsSpan(headers + 4).IndexOf("NLXR"u8)
            : seed.Read(log).AsSpan().IndexOf("NLXC"u8);
        for (int offset = 0; offset < lastCommit; offset += 3)
        {
            using WalTestStore store = seed.Clone();
            store.FlipBit(log, offset);
            if (offset < headers || (offset >= firstCommit && offset < coveredEnd))
            {
                using DatabaseDataSource db = store.Open();
                Assert.Equal(WalTestStore.Ids(15UL), WalTestStore.ReadIds(db));
            }
            else
            {
                _ = Assert.Throws<DatabaseCorruptionException>(() => store.Open().Dispose());
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenOnlyAnOlderSnapshotIsLeftAndTheCoveredLogWasDamaged_ThrowsInsteadOfLosingCommits(bool encrypted)
    {
        using WalTestStore store = new(encrypted);
        using (DatabaseDataSource db = store.Open())
        {
            WalTestStore.Insert(db, 1UL, 5UL);
            _ = db.CreateSnapshot(pruneWalSegments: false);
            WalTestStore.Insert(db, 6UL, 10UL);
            _ = db.CreateSnapshot(pruneWalSegments: false);
        }

        // Cut the log inside commits that the newest snapshot covers, and let the store drop the rest of it.
        string log = Assert.Single(store.LogFiles);
        byte[] bytes = store.Read(log);
        store.Write(log, bytes.AsSpan(0, bytes.Length - 300));
        store.Delete(Path.ChangeExtension(log, ".idx"));
        using (DatabaseDataSource db = store.Open())
        {
            Assert.Equal(WalTestStore.Ids(10UL), WalTestStore.ReadIds(db));
            WalTestStore.Insert(db, 11UL);
        }

        store.Delete("snap_00000000000000000010.dat");
        _ = Assert.Throws<DatabaseCorruptionException>(() => store.Open().Dispose());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplayCommitsFrom_WhenCoveredCommitsWereDamaged_ThrowsInsteadOfSkippingThem(bool encrypted)
    {
        using WalTestStore store = CreateStore(encrypted, commits: 10UL, snapshotAt: 10UL);
        string log = Assert.Single(store.LogFiles);
        store.FlipBit(log, store.Read(log).Length / 2);
        store.Delete(Path.ChangeExtension(log, ".idx"));

        using DatabaseDataSource db = store.Open();
        _ = Assert.ThrowsAny<Exception>(() => db.ReplayCommitsFrom(LogSequenceNumber.Zero, static (_, _, _) => { }));
    }

    [Fact]
    public void ReplayCommitsFrom_AfterASnapshotPrunedTheLog_StreamsWhatIsLeft()
    {
        using WalTestStore store = new(encrypted: false);
        using DatabaseDataSource db = store.Open(static options => options.RetainedSnapshotCount = 1);
        WalTestStore.Insert(db, 1UL, 5UL);
        _ = db.CreateSnapshot();
        WalTestStore.Insert(db, 6UL, 8UL);

        List<ulong> streamed = [];
        _ = db.ReplayCommitsFrom(LogSequenceNumber.Zero, (lsn, _, _) => streamed.Add(lsn.Value));
        Assert.Equal([6UL, 7UL, 8UL], streamed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_WhenATornCommitCarriesACopyOfTheLog_DoesNotReplayTheCopy(bool encrypted)
    {
        using WalTestStore store = new(encrypted);
        string log;
        int start;
        using (DatabaseDataSource db = store.Open())
        {
            WalTestStore.Insert(db, 1UL, 5UL);
            log = Assert.Single(store.LogFiles);
            byte[] copy = store.Read(log);
            start = copy.Length;
            _ = db.ExecuteTransaction(copy, static (tx, data) => _ = tx.Insert(new IssueBlobRow { Id = 1UL, Data = data }));
        }

        store.FlipBit(log, start + 10);
        using DatabaseDataSource reopened = store.Open();
        Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(reopened));
        Assert.Equal(5UL, reopened.CurrentLsn.Value);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Open_WhenTheNewestSnapshotAndTheLastCommitItCoversAreDamaged_ThrowsInsteadOfLosingIt(bool encrypted, bool openBetween)
    {
        foreach (int bodyLength in new int[] { 20, 5000 })
        {
            using WalTestStore store = new(encrypted);
            using (DatabaseDataSource db = store.Open())
            {
                WalTestStore.Insert(db, 1UL, 5UL);
                _ = db.CreateSnapshot(pruneWalSegments: false);
                WalTestStore.Insert(db, 6UL, bodyLength);
                _ = db.CreateSnapshot(pruneWalSegments: false);
            }

            string log = store.LogFiles[^1];
            store.FlipBit(log, store.Read(log).Length - 5);
            store.Delete(Path.ChangeExtension(log, ".idx"));
            if (openBetween)
            {
                using DatabaseDataSource db = store.Open();
                Assert.Equal(WalTestStore.Ids(6UL), WalTestStore.ReadIds(db));
                _ = Assert.Throws<InvalidOperationException>(() => db.ReplayCommitsFrom(LogSequenceNumber.Zero, static (_, _, _) => { }));
            }

            store.FlipBit("snap_00000000000000000006.dat", 300L);
            _ = Assert.Throws<DatabaseCorruptionException>(() => store.Open().Dispose());
            using DatabaseRescueResult rescue = store.OpenRescue();
            Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(rescue.DataSource));
            Assert.Contains(rescue.Report.Damages, static damage => damage.FirstLostLsn?.Value == 6UL);
        }
    }

    [Theory]
    [InlineData(WalSyncMode.Buffered, 0.01)]
    [InlineData(WalSyncMode.Buffered, 0.5)]
    [InlineData(WalSyncMode.Buffered, 0.99)]
    [InlineData(WalSyncMode.FlushPerCommit, 0.5)]
    [InlineData(WalSyncMode.FlushPerCommit, 0.99)]
    public void Open_WhenAReencryptedLogIsDamaged_FailsOnlyWhenTheSnapshotDoesNotCoverIt(WalSyncMode syncMode, double position)
    {
        foreach (bool covered in new bool[] { false, true })
        {
            using WalTestStore store = new(encrypted: true);
            using (DatabaseDataSource db = OpenLarge(store))
            {
                for (ulong id = 1UL; id <= 100UL; id++)
                {
                    WalTestStore.Insert(db, id, bodyLength: 2000);
                }

                db.RotateEncryptionKey(WalTestStore.CreateKey(0x42), reencryptFiles: true);
                if (covered)
                {
                    _ = db.CreateSnapshot(pruneWalSegments: false);
                }
            }

            string log = Assert.Single(store.LogFiles);
            store.FlipBit(log, (long)(store.Read(log).Length * position));
            if (covered)
            {
                using DatabaseDataSource db = OpenLarge(store);
                Assert.Equal(WalTestStore.Ids(100UL), WalTestStore.ReadIds(db));
            }
            else
            {
                _ = Assert.Throws<DatabaseCorruptionException>(() => OpenLarge(store).Dispose());
            }
        }

        DatabaseDataSource OpenLarge(WalTestStore store) => store.Open(options =>
        {
            options.SyncMode = syncMode;
            options.MaxWalSegmentBytes = 1L << 20;
        });
    }

    [Fact]
    public void Open_WhenAPlainStoreWithATornEndIsEncryptedInPlace_RecoversLikeThePlainStore()
    {
        using WalTestStore store = new(encrypted: false);
        string log;
        int tornAt;
        using (DatabaseDataSource db = store.Open(static options => options.SyncMode = WalSyncMode.Buffered))
        {
            WalTestStore.Insert(db, 1UL, 5UL);
            db.FlushWal();
            log = Assert.Single(store.LogFiles);
            tornAt = store.Read(log).Length;
            WalTestStore.Insert(db, 6UL, 8UL);
        }

        // A cut may keep a later write and lose an earlier one as long as neither was flushed.
        byte[] bytes = store.Read(log);
        bytes.AsSpan(tornAt, 60).Clear();
        store.Write(log, bytes);

        using WalTestStore encrypted = store.Clone();
        using (DatabaseDataSource plain = store.Open())
        {
            Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(plain));
        }

        using DatabaseDataSource db2 = new DatabaseDataSourceBuilder()
            .UseStorageDevice(encrypted.Device)
            .UseEncryption(WalTestStore.CreateKey(0x42), static options => options.PlaintextPolicy = DatabasePlaintextPolicy.EncryptInPlace)
            .RegisterTable<IssueMsg>()
            .RegisterTable<IssueBlobRow>()
            .Build();
        Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db2));
    }

    [Fact]
    public void RotateEncryptionKey_WhenOnlyCoveredLogAndAnIndexAreDamaged_ReencryptsTheStore()
    {
        using WalTestStore store = CreateStore(encrypted: true, commits: 200UL, snapshotAt: 199UL);
        string log = store.LogFiles[0];
        store.FlipBit(log, store.Read(log).Length / 2);
        store.Write(Path.ChangeExtension(log, ".idx"), new byte[] { 1, 2, 3 });
        using (DatabaseDataSource db = store.Open())
        {
            db.RotateEncryptionKey(WalTestStore.CreateKey(0x42), reencryptFiles: true);
            WalTestStore.Insert(db, 201UL);
        }

        using DatabaseDataSource reopened = store.Open();
        Assert.Equal(WalTestStore.Ids(201UL), WalTestStore.ReadIds(reopened));
    }

    private static WalTestStore CreateStore(bool encrypted, ulong commits, ulong snapshotAt)
    {
        WalTestStore store = new(encrypted);
        using DatabaseDataSource db = store.Open();
        WalTestStore.Insert(db, 1UL, snapshotAt);
        _ = db.CreateSnapshot(pruneWalSegments: false);
        WalTestStore.Insert(db, snapshotAt + 1UL, commits);
        return store;
    }
}
