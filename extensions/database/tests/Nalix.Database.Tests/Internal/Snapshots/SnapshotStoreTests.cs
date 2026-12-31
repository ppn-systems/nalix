// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Snapshots;

public sealed class SnapshotStoreTests
{
    [Fact]
    public void CreateSnapshot_WithMultiChunkAndRetentionPruning_RecoversStateAndRejectsMismatch()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.RetainedSnapshotCount = 2)
            .UseStorageDevice(device)
            .RegisterTable<ulong, ArenaPlayer>()
            .Build())
        {
            byte[] badge = new byte[64];
            Array.Fill(badge, (byte)0xAB);

            _ = db.ExecuteTransaction(badge, static (tx, b) =>
            {
                TableSet<ulong, ArenaPlayer> players = tx.Table<ulong, ArenaPlayer>();
                for (int i = 1; i <= 2500; i++)
                {
                    _ = players.Insert(new ArenaPlayer
                    {
                        Name = $"chunk_player_{i}",
                        GuildId = (uint)(i & 7),
                        Score = i,
                        Badge = b
                    });
                }
            });

            _ = db.CreateSnapshot(pruneWalSegments: true);

            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, ArenaPlayer>().Update(new ArenaPlayer
                {
                    Id = 1UL,
                    Name = "chunk_player_1",
                    GuildId = 99U,
                    Score = 999999,
                    Badge = new byte[] { 9, 8, 7 }
                });
            });
            _ = db.CreateSnapshot(pruneWalSegments: true);

            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, ArenaPlayer>().Delete(2500UL);
            });
            _ = db.CreateSnapshot(pruneWalSegments: true);
        }

        int snapshotFiles = 0;
        IReadOnlyList<string> files = device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].EndsWith(".dat", StringComparison.Ordinal))
            {
                snapshotFiles++;
            }
        }

        Assert.Equal(2, snapshotFiles);

        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, ArenaPlayer>()
            .Build())
        {
            recovered.Read(static snap =>
            {
                Assert.Equal(2499, snap.Count<ulong, ArenaPlayer>());
                Assert.True(snap.TryFindByKey<ulong, ArenaPlayer>(1UL, out ArenaPlayer first));
                Assert.Equal(999999, first.Score);
                Assert.Equal(99U, first.GuildId);
                Assert.False(snap.TryFindByKey<ulong, ArenaPlayer>(2500UL, out _));
            });
        }

        _ = Assert.Throws<DatabaseSchemaMismatchException>(() =>
        {
            using DatabaseDataSource mismatched = new DatabaseDataSourceBuilder()
                .UseStorageDevice(device)
                .RegisterTable<ulong, ArenaPlayerV2ChangedSchema>()
                .Build();
        });
    }

    [Fact]
    public void CreateSnapshot_WithWalPruningAndBufferedSync_RecoversExactState()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.MaxWalSegmentBytes = 4096L;
                opts.SyncMode = WalSyncMode.Buffered;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 120; i++)
            {
                int idx = i;
                _ = db.ExecuteTransaction(idx, static (tx, state) =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = $"snap_{state}",
                        Balance = state
                    });
                });
            }

            LogSequenceNumber snapLsn = db.CreateSnapshot(pruneWalSegments: true);
            Assert.Equal(120UL, snapLsn.Value);

            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, DstAccount>().Update(new DstAccount
                {
                    Id = 1UL,
                    Handle = "snap_1_updated",
                    Balance = 9999L
                });
            });

            db.FlushWal();
        }

        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.MaxWalSegmentBytes = 4096L;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            Assert.Equal(121UL, recovered.CurrentLsn.Value);
            recovered.Read(static snap =>
            {
                Assert.Equal(120, snap.Count<ulong, DstAccount>());
                Assert.True(snap.TryFindByKey<ulong, DstAccount>(1UL, out DstAccount updated));
                Assert.Equal("snap_1_updated", updated.Handle);
                Assert.Equal(9999L, updated.Balance);
            });
        }
    }

    [Fact]
    public void Build_WhenNewestSnapshotCorruptAndWalSkipsEphemeralOnlyLsn_FallsBackToOlderSnapshot()
    {
        using InMemoryStorageDevice device = new();

        static DatabaseDataSource Open(InMemoryStorageDevice device) => new DatabaseDataSourceBuilder()
            .Configure(static opts => opts.RetainedSnapshotCount = 2)
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .RegisterTable<ulong, TxEvent>()
            .Build();

        string newestSnapshot;
        using (DatabaseDataSource db = Open(device))
        {
            _ = db.ExecuteTransaction(static tx =>
                _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount { Handle = "first", Balance = 1L }));
            Assert.Equal(1UL, db.CreateSnapshot().Value);

            // Consumes LSN 2 without writing a WAL frame, so the next segment starts at LSN 3.
            _ = db.ExecuteTransaction(static tx =>
                _ = tx.Table<ulong, TxEvent>().Insert(new TxEvent { Kind = "ephemeral" }));

            _ = db.ExecuteTransaction(static tx =>
                _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount { Handle = "second", Balance = 2L }));
            LogSequenceNumber newest = db.CreateSnapshot();
            Assert.Equal(3UL, newest.Value);
            newestSnapshot = $"snap_{newest.Value:D20}.dat";
        }

        Assert.True(device.FileExists("wal_00000000000000000003.seg"));
        long length;
        using (IStorageFile file = device.OpenFile(newestSnapshot, writable: false))
        {
            length = file.Length;
        }

        device.CorruptFileByte(newestSnapshot, length - 2L);

        using DatabaseDataSource recovered = Open(device);
        recovered.Read(static snap =>
        {
            Assert.Equal(2, snap.Count<ulong, DstAccount>());
            Assert.True(snap.TryFindByKey<ulong, DstAccount>(2UL, out DstAccount second));
            Assert.Equal("second", second.Handle);
        });
    }
}
