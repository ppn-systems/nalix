// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Concurrency;
using Nalix.Database.Internal.Snapshots;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Internal.Transactions;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Hashing;
using Nalix.Framework.Tasks;

namespace Nalix.Database.Tests.Internal.Wal;

public sealed class WalHardeningTests
{
    [Fact]
    public async Task RollbackToSavepoint_InBufferedModeWhenLaterBatchFails_PreservesPriorBufferedCommits()
    {
        using TaskManager taskManager = new();
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.Buffered;
                opts.WalFlushIntervalMs = 0;
                opts.MaxGroupCommitBatchSize = 16;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, ArenaPlayer>()
            .Build())
        {
            await using DatabasePartition partition = new(db, taskManager);

            LogSequenceNumber firstLsn = await partition.ExecuteAsync(static tx =>
            {
                _ = tx.Insert(new ArenaPlayer
                {
                    Name = "buffered_survivor",
                    GuildId = 1U,
                    Score = 100,
                    Badge = new byte[] { 1, 2, 3 }
                });
            });
            Assert.Equal(1UL, firstLsn.Value);

            using ManualResetEventSlim gateEntered = new(false);
            using ManualResetEventSlim gateRelease = new(false);
            Task<LogSequenceNumber> gateTask = partition.ExecuteAsync(
                (gateEntered, gateRelease),
                static (_, g) =>
                {
                    g.gateEntered.Set();
                    g.gateRelease.Wait();
                }).AsTask();

            Assert.True(gateEntered.Wait(TimeSpan.FromSeconds(5)));

            byte[] largeBadge = new byte[40_000];
            Array.Fill(largeBadge, (byte)0x5A);

            // The batch does not fit into the write buffer, so its first frame is written to the log: fail that write.
            device.ArmTornWrite(persistByteCount: 1000);

            Task<LogSequenceNumber> tx2 = partition.ExecuteAsync(largeBadge, static (tx, b) =>
            {
                _ = tx.Insert(new ArenaPlayer
                {
                    Name = "rolled_back_1",
                    GuildId = 2U,
                    Score = 200,
                    Badge = b
                });
            }).AsTask();

            Task<LogSequenceNumber> tx3 = partition.ExecuteAsync(largeBadge, static (tx, b) =>
            {
                _ = tx.Insert(new ArenaPlayer
                {
                    Name = "rolled_back_2",
                    GuildId = 3U,
                    Score = 300,
                    Badge = b
                });
            }).AsTask();

            gateRelease.Set();
            _ = await gateTask;

            _ = await Assert.ThrowsAsync<IOException>(async () => await tx2);
            _ = await Assert.ThrowsAsync<IOException>(async () => await tx3);

            Assert.Equal(1UL, db.CurrentLsn.Value);
            db.Read(static snap =>
            {
                Assert.Equal(1, snap.Count<ulong, ArenaPlayer>());
                Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(1UL, out ArenaPlayer survivor));
                Assert.Equal("buffered_survivor", survivor.Name);
            });
        }

        using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.SyncMode = WalSyncMode.Buffered)
            .UseStorageDevice(device)
            .RegisterTable<ulong, ArenaPlayer>()
            .Build();

        Assert.Equal(1UL, reopened.CurrentLsn.Value);
        reopened.Read(static snap =>
        {
            Assert.Equal(1, snap.Count<ulong, ArenaPlayer>());
            Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(1UL, out ArenaPlayer survivor));
            Assert.Equal("buffered_survivor", survivor.Name);
        });
    }

    [Fact]
    public void ExecuteTransaction_WhenFlushFailureArmed_RollsBackWalFrameAndDoesNotResurrectOnReopen()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Insert(new DstAccount { Handle = "committed_1", Balance = 500L });
            });

            device.ArmFlushFailure();

            _ = Assert.Throws<IOException>(() =>
                db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new DstAccount { Handle = "ghost_2", Balance = 999L });
                }));

            Assert.Equal(1UL, db.CurrentLsn.Value);
            db.Read(static snap =>
            {
                Assert.Equal(1, snap.Count<ulong, DstAccount>());
                Assert.False(snap.TryFindByKey<ulong, DstAccount>(2UL, out _));
            });
        }

        using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build();

        Assert.Equal(1UL, reopened.CurrentLsn.Value);
        reopened.Read(static snap =>
        {
            Assert.Equal(1, snap.Count<ulong, DstAccount>());
            Assert.True(snap.TryFindByKey<ulong, DstAccount>(1UL, out DstAccount first));
            Assert.Equal("committed_1", first.Handle);
            Assert.False(snap.TryFindByKey<ulong, DstAccount>(2UL, out _));
        });
    }

    [Fact]
    public void Recovery_AfterIntraTransactionUniqueIndexSwap_RecoversWithoutDuplicateKeyException()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Insert(new DstAccount { Handle = "alpha", Balance = 10L });
                _ = tx.Insert(new DstAccount { Handle = "beta", Balance = 20L });
            });

            _ = db.ExecuteTransaction(static tx =>
            {
                TableSet<ulong, DstAccount> table = tx.Table<ulong, DstAccount>();
                _ = table.Update(new DstAccount { Id = 1UL, Handle = "__swap_tmp__", Balance = 10L });
                _ = table.Update(new DstAccount { Id = 2UL, Handle = "alpha", Balance = 20L });
                _ = table.Update(new DstAccount { Id = 1UL, Handle = "beta", Balance = 10L });
            });
        }

        using DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build();

        recovered.Read(static snap =>
        {
            Assert.Equal(2, snap.Count<ulong, DstAccount>());
            Assert.True(snap.TryFindByKey<ulong, DstAccount>(1UL, out DstAccount row1));
            Assert.True(snap.TryFindByKey<ulong, DstAccount>(2UL, out DstAccount row2));
            Assert.Equal("beta", row1.Handle);
            Assert.Equal("alpha", row2.Handle);
        });
    }

    [Fact]
    public async Task ExecutePartitionBatch_WhenRollbackIncludesEphemeralAndPersistentTables_SucceedsWithoutArgumentOutOfRangeException()
    {
        using TaskManager taskManager = new();
        using InMemoryStorageDevice device = new();
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.FlushPerCommit;
                opts.MaxGroupCommitBatchSize = 16;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, TxEvent>()
            .RegisterTable<uint, HardeningFaction>()
            .Build();

        await using DatabasePartition partition = new(db, taskManager);

        using ManualResetEventSlim gateEntered = new(false);
        using ManualResetEventSlim gateRelease = new(false);
        Task<LogSequenceNumber> gateTask = partition.ExecuteAsync(
            (gateEntered, gateRelease),
            static (_, g) =>
            {
                g.gateEntered.Set();
                g.gateRelease.Wait();
            }).AsTask();

        Assert.True(gateEntered.Wait(TimeSpan.FromSeconds(5)));

        device.ArmFlushFailure();

        Task<LogSequenceNumber> tx1 = partition.ExecuteAsync(static tx =>
        {
            _ = tx.Insert(new TxEvent { Kind = "ephemeral_1" });
            _ = tx.Insert(new HardeningFaction { Id = 1U, Name = "Faction1" });
        }).AsTask();

        Task<LogSequenceNumber> tx2 = partition.ExecuteAsync(static tx =>
        {
            _ = tx.Insert(new TxEvent { Kind = "ephemeral_2" });
            _ = tx.Insert(new HardeningFaction { Id = 2U, Name = "Faction2" });
        }).AsTask();

        gateRelease.Set();
        _ = await gateTask;

        _ = await Assert.ThrowsAsync<IOException>(async () => await tx1);
        _ = await Assert.ThrowsAsync<IOException>(async () => await tx2);

        db.Read(static snap =>
        {
            Assert.Equal(0, snap.Count<ulong, TxEvent>());
            Assert.Equal(0, snap.Count<uint, HardeningFaction>());
        });
    }

    [Fact]
    public void ReplayCommitsFrom_WhenIdxEntryChecksumCorrupt_FallsBackToFullSegmentScan()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 5; i++)
            {
                _ = db.ExecuteTransaction(i, static (tx, idx) =>
                {
                    _ = tx.Insert(new DstAccount { Handle = $"chk_{idx}", Balance = idx });
                });
            }
        }

        string idxFile = FindSingleIdxFile(device);
        device.CorruptFileByte(idxFile, offset: 20L + 20L + 16L);

        using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build();

        List<ulong> replayed = [];
        int count = reopened.ReplayCommitsFrom(LogSequenceNumber.Zero, (lsn, _, _) => replayed.Add(lsn.Value));
        Assert.Equal(5, count);
        Assert.Equal(new ulong[] { 1UL, 2UL, 3UL, 4UL, 5UL }, replayed);
    }

    [Fact]
    public void ReplayCommitsFrom_WhenIdxHasNonMonotonicOffset_FallsBackToFullSegmentScan()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 5; i++)
            {
                _ = db.ExecuteTransaction(i, static (tx, idx) =>
                {
                    _ = tx.Insert(new DstAccount { Handle = $"mono_{idx}", Balance = idx });
                });
            }
        }

        string idxFile = FindSingleIdxFile(device);
        using (IStorageFile file = device.OpenFile(idxFile, writable: true))
        {
            Span<byte> entry0 = stackalloc byte[20];
            Span<byte> entry1 = stackalloc byte[20];
            Assert.Equal(20, file.ReadAt(20L, entry0));
            Assert.Equal(20, file.ReadAt(40L, entry1));

            long offset0 = BinaryPrimitives.ReadInt64LittleEndian(entry0.Slice(8, 8));
            BinaryPrimitives.WriteInt64LittleEndian(entry1.Slice(8, 8), offset0);

            Span<byte> hashInput = stackalloc byte[20];
            BinaryPrimitives.WriteInt32LittleEndian(hashInput[..4], 1);
            entry1[..16].CopyTo(hashInput.Slice(4, 16));
            uint recomputedHash = XxHash32.Compute(hashInput);
            BinaryPrimitives.WriteUInt32LittleEndian(entry1.Slice(16, 4), recomputedHash);

            file.WriteAt(40L, entry1);
            file.Flush(flushToDisk: true);
        }

        using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build();

        List<ulong> replayed = [];
        int count = reopened.ReplayCommitsFrom(LogSequenceNumber.Zero, (lsn, _, _) => replayed.Add(lsn.Value));
        Assert.Equal(5, count);
        Assert.Equal(new ulong[] { 1UL, 2UL, 3UL, 4UL, 5UL }, replayed);
    }

    [Fact]
    public void TryLoadLatestValidSnapshot_WhenPrimarySnapshotCorrupt_ClearsPartiallyPopulatedTablesBeforeFallback()
    {
        using InMemoryStorageDevice device = new();
        SnapshotStore store = new(device);

        TableStorage<uint, HardeningFaction> factions = new(0, 64);
        TableStorage<ulong, DstAccount> accounts = new(1, 64);
        UndoLog undoLog = new();
        ChangeLog changeLog = new();
        Dictionary<TableId, ITableStorage> tables = new()
        {
            [HardeningFaction.Schema.Id] = factions,
            [DstAccount.Schema.Id] = accounts
        };

        _ = factions.Insert(new HardeningFaction { Id = 1U, Name = "Snap1Faction" }, undoLog, changeLog);
        _ = accounts.Insert(new DstAccount { Handle = "snap1_acc", Balance = 10L }, undoLog, changeLog);

        store.WriteSnapshotToTempFile(
            new LogSequenceNumber(1UL),
            tables.Values,
            compress: false,
            out string temp1,
            out string final1,
            schemaVersion: 0);
        _ = store.CommitTempSnapshot(temp1, final1, retainedSnapshotCount: 2);

        _ = factions.Insert(new HardeningFaction { Id = 2U, Name = "PrimaryOnlyFaction" }, undoLog, changeLog);
        _ = accounts.Insert(new DstAccount { Handle = "primary_only_acc", Balance = 20L }, undoLog, changeLog);

        store.WriteSnapshotToTempFile(
            new LogSequenceNumber(2UL),
            tables.Values,
            compress: false,
            out string temp2,
            out string final2,
            schemaVersion: 0);
        _ = store.CommitTempSnapshot(temp2, final2, retainedSnapshotCount: 2);

        // The checksum at the end of the stream. Behind it is only the directory, which this open does not read.
        long endOfStream;
        using (IStorageFile snap2File = device.OpenFile(final2, writable: false))
        {
            byte[] directoryLength = new byte[sizeof(int)];
            _ = snap2File.ReadAt(snap2File.Length - 16L, directoryLength);
            endOfStream = snap2File.Length - 16L - BitConverter.ToInt32(directoryLength);
        }

        device.CorruptFileByte(final2, endOfStream - 2L);

        bool loaded = store.TryLoadLatestValidSnapshot(
            tables,
            minFallbackWalBaseLsn: new LogSequenceNumber(1UL),
            allowAutomaticSchemaUpgrade: false,
            currentSchemaVersion: 0,
            out LogSequenceNumber loadedLsn);

        Assert.True(loaded);
        Assert.Equal(1UL, loadedLsn.Value);
        Assert.Equal(1, factions.Count);
        Assert.True(factions.TryFindByKey(1U, out HardeningFaction faction1));
        Assert.Equal("Snap1Faction", faction1.Name);
        Assert.False(factions.TryFindByKey(2U, out _));
        Assert.Equal(1, accounts.Count);
        Assert.True(accounts.TryFindByKey(1UL, out _));
        Assert.False(accounts.TryFindByKey(2UL, out _));
    }

    [Fact]
    public void Recovery_BufferedFrameCorruptedBeforeFrameProvingLaterSync_ThrowsInsteadOfTruncating()
    {
        const string walName = "wal_00000000000000000001.seg";
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.SyncMode = WalSyncMode.Buffered;
                opts.WalFlushIntervalMs = 0;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            _ = db.ExecuteTransaction(static tx => tx.Insert(new DstAccount { Handle = "lsn_1", Balance = 1L }));
            db.FlushWal();

            // LSN 2 and 3 are buffered in the same sync window, so both frames carry synced LSN 1.
            _ = db.ExecuteTransaction(static tx => tx.Insert(new DstAccount { Handle = "lsn_2", Balance = 2L }));
            _ = db.ExecuteTransaction(static tx => tx.Insert(new DstAccount { Handle = "lsn_3", Balance = 3L }));
            db.FlushWal();

            // LSN 4 carries synced LSN 3, proving LSN 2 was fsynced.
            _ = db.ExecuteTransaction(static tx => tx.Insert(new DstAccount { Handle = "lsn_4", Balance = 4L }));
        }

        byte[] raw;
        using (IStorageFile walFile = device.OpenFile(walName, writable: false))
        {
            raw = new byte[walFile.Length];
            Assert.Equal(raw.Length, walFile.ReadAt(0L, raw));
        }

        int frame1 = raw.AsSpan().IndexOf("NLXC"u8);
        Assert.True(frame1 >= 0);
        int frame2 = frame1 + 1 + raw.AsSpan(frame1 + 1).IndexOf("NLXC"u8);
        Assert.True(frame2 > frame1);
        Assert.Equal(2UL, BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(frame2 + 4, 8)));

        // Damage the payload of LSN 2 (frame header is 48 bytes).
        device.CorruptFileByte(walName, frame2 + 48L + 1L);

        DatabaseCorruptionException ex = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .Configure(static opts => opts.SyncMode = WalSyncMode.Buffered)
                .UseStorageDevice(device)
                .RegisterTable<ulong, DstAccount>()
                .Build();
        });
        Assert.Contains("later synced commits", ex.Message, StringComparison.Ordinal);
    }

    private static string FindSingleIdxFile(InMemoryStorageDevice device)
    {
        IReadOnlyList<string> files = device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].EndsWith(".idx", StringComparison.Ordinal))
            {
                return files[i];
            }
        }

        throw new InvalidOperationException("No .idx file found in device.");
    }
}
