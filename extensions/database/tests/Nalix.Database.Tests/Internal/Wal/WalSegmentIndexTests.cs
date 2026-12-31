// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Wal;

public sealed class WalSegmentIndexTests
{
    [Fact]
    public void ReplayCommitsFrom_AcrossMultipleSegments_SeeksViaIndexAndStreamsExactCommits()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.MaxWalSegmentBytes = 4096L;
                opts.SyncMode = WalSyncMode.FlushPerCommit;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 140; i++)
            {
                _ = db.ExecuteTransaction(i, static (tx, idx) =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = $"idx_user_{idx}",
                        Balance = idx * 10L
                    });
                });
            }

            List<ulong> replayedLsns = [];
            int count = db.ReplayCommitsFrom(new LogSequenceNumber(100UL), (lsn, ts, payload) =>
            {
                Assert.True(payload.Length > 0);
                replayedLsns.Add(lsn.Value);
            });

            Assert.Equal(40, count);
            Assert.Equal(101UL, replayedLsns[0]);
            Assert.Equal(140UL, replayedLsns[^1]);
        }

        IReadOnlyList<string> files = device.ListFiles();
        int idxFiles = 0;
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].EndsWith(".idx", StringComparison.Ordinal))
            {
                idxFiles++;
            }
        }

        Assert.True(idxFiles >= 2);
    }

    [Fact]
    public void Build_WhenWalIndexFileMissingOrTruncated_RebuildsIndexAndRecoversState()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 10; i++)
            {
                _ = db.ExecuteTransaction(i, static (tx, idx) =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = $"heal_{idx}",
                        Balance = idx
                    });
                });
            }
        }

        string? idxFile = null;
        IReadOnlyList<string> files = device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].EndsWith(".idx", StringComparison.Ordinal))
            {
                idxFile = files[i];
                break;
            }
        }

        Assert.NotNull(idxFile);
        device.DeleteFile(idxFile!);

        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            Assert.True(device.FileExists(idxFile!));
            Assert.Equal(10UL, recovered.CurrentLsn.Value);

            List<ulong> tail = [];
            int replayed = recovered.ReplayCommitsFrom(new LogSequenceNumber(7UL), (lsn, _, _) => tail.Add(lsn.Value));
            Assert.Equal(3, replayed);
            Assert.Equal([8UL, 9UL, 10UL], tail);
        }
    }

    [Fact]
    public void Build_WhenTornTailTruncatedWithCompleteIndex_NextRolloverAndReopenKeepAllRows()
    {
        using InMemoryStorageDevice device = new();
        SeedThreeAccountsAndCorruptLastFrame(device, maxSegmentBytes: 8192L);

        using (DatabaseDataSource db = OpenAccounts(device, maxSegmentBytes: 8192L))
        {
            Assert.Equal(2UL, db.CurrentLsn.Value);

            // Larger than the remaining segment space, so it rolls over into a new segment.
            _ = db.ExecuteTransaction(static tx =>
                _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount { Handle = new string('z', 9000), Balance = 3L }));
        }

        using DatabaseDataSource reopened = OpenAccounts(device, maxSegmentBytes: 8192L);
        reopened.Read(static snap => Assert.Equal(3, snap.Count<ulong, DstAccount>()));
    }

    [Fact]
    public void ReplayCommitsFrom_AfterTornTailTruncatedWithCompleteIndex_StreamsEachCommitOnce()
    {
        using InMemoryStorageDevice device = new();
        SeedThreeAccountsAndCorruptLastFrame(device, maxSegmentBytes: 64L * 1024L * 1024L);

        using DatabaseDataSource db = OpenAccounts(device, maxSegmentBytes: 64L * 1024L * 1024L);
        Assert.Equal(2UL, db.CurrentLsn.Value);

        _ = db.ExecuteTransaction(static tx =>
            _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount { Handle = "after_repair", Balance = 3L }));

        List<ulong> lsns = [];
        _ = db.ReplayCommitsFrom(LogSequenceNumber.Zero, (lsn, _, _) => lsns.Add(lsn.Value));
        Assert.Equal([1UL, 2UL, 3UL], lsns);
    }

    private static DatabaseDataSource OpenAccounts(InMemoryStorageDevice device, long maxSegmentBytes)
        => new DatabaseDataSourceBuilder()
            .Configure(opts =>
            {
                opts.MaxWalSegmentBytes = maxSegmentBytes;
                opts.SyncMode = WalSyncMode.FlushPerCommit;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build();

    private static void SeedThreeAccountsAndCorruptLastFrame(InMemoryStorageDevice device, long maxSegmentBytes)
    {
        using (DatabaseDataSource db = OpenAccounts(device, maxSegmentBytes))
        {
            for (int i = 1; i <= 3; i++)
            {
                _ = db.ExecuteTransaction(i, static (tx, idx) =>
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount { Handle = $"torn_{idx}", Balance = idx }));
            }
        }

        string segment = device.ListFiles().Single(static f => f.EndsWith(".seg", StringComparison.Ordinal));
        Assert.True(device.FileExists(segment[..^4] + ".idx"));

        long length;
        using (IStorageFile file = device.OpenFile(segment, writable: false))
        {
            length = file.Length;
        }

        device.CorruptFileByte(segment, length - 1L);
    }
}
