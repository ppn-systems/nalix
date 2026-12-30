// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Options;
using Nalix.Database.Storage;

namespace Nalix.Database.Tests.Simulation;

[Table("dst_accounts", IsPublic = true)]
public partial struct DstAccount
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Handle;

    public long Balance;
}

public sealed class DeterministicCrashRecoveryTests
{
    private sealed class SteppingTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public void AdvanceMilliseconds(long ms) => _now = _now.AddMilliseconds(ms);

        public override DateTimeOffset GetUtcNow() => _now;
    }

    [Fact]
    public void Recovery_AfterMultiSegmentRolloverAndTornWrite_PreservesCommittedState()
    {
        using InMemoryStorageDevice device = new();
        SteppingTimeProvider clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.MaxWalSegmentBytes = 4096L;
            })
            .UseStorageDevice(device)
            .UseTimeProvider(clock)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 150; i++)
            {
                int idx = i;
                clock.AdvanceMilliseconds(5);
                _ = db.ExecuteTransaction(idx, static (tx, state) =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = $"user_{state}",
                        Balance = state * 100L
                    });
                });
            }

            device.ArmTornWrite(persistByteCount: 19);
            _ = Assert.Throws<IOException>(() =>
                db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = "user_151",
                        Balance = 15100L
                    });
                }));
        }

        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.MaxWalSegmentBytes = 4096L;
            })
            .UseStorageDevice(device)
            .UseTimeProvider(clock)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            Assert.Equal(150UL, recovered.CurrentLsn.Value);
            recovered.Read(static snap =>
            {
                Assert.Equal(150, snap.Count<ulong, DstAccount>());
                Assert.True(snap.TryFindByKey<ulong, DstAccount>(150UL, out DstAccount last));
                Assert.Equal("user_150", last.Handle);
                Assert.Equal(15000L, last.Balance);
            });
        }
    }

    [Fact]
    public void Recovery_WhenDiskByteCorrupted_ThrowsDatabaseCorruptionException()
    {
        using InMemoryStorageDevice device = new();
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                {
                    Handle = "corrupt_target",
                    Balance = 500L
                });
            });
        }

        IReadOnlyList<string> files = device.ListFiles();
        string walFile = Assert.Single(files);
        device.CorruptFileByte(walFile, offset: 24L);

        _ = Assert.Throws<DatabaseCorruptionException>(() =>
        {
            using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .UseStorageDevice(device)
                .RegisterTable<ulong, DstAccount>()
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
}
