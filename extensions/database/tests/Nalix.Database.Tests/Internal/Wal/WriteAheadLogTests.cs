// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Internal.Wal;

public sealed class WriteAheadLogTests
{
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
        string walFile = Assert.Single(files, static f => f.EndsWith(".seg", StringComparison.Ordinal));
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
    public void Recovery_WhenTailSegmentTornDuringHeaderWrite_DeletesIncompleteTailAndRecovers()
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
                    Handle = "initial_ok",
                    Balance = 100L
                });
            });

            _ = db.CreateSnapshot(pruneWalSegments: true);

            device.ArmTornWrite(persistByteCount: 10);
            _ = Assert.Throws<IOException>(() =>
                db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = "torn_header_tx",
                        Balance = 200L
                    });
                }));
        }

        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            Assert.Equal(1UL, recovered.CurrentLsn.Value);
            recovered.Read(static snap =>
            {
                Assert.Equal(1, snap.Count<ulong, DstAccount>());
                Assert.True(snap.TryFindByKey<ulong, DstAccount>(1UL, out DstAccount row));
                Assert.Equal("initial_ok", row.Handle);
            });

            _ = recovered.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                {
                    Handle = "post_recovery_ok",
                    Balance = 300L
                });
            });
        }

        using (DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            Assert.Equal(2UL, reopened.CurrentLsn.Value);
            reopened.Read(static snap =>
            {
                Assert.Equal(2, snap.Count<ulong, DstAccount>());
                Assert.True(snap.TryFindByKey<ulong, DstAccount>(1UL, out DstAccount first));
                Assert.Equal("initial_ok", first.Handle);
                Assert.True(snap.TryFindByKey<ulong, DstAccount>(2UL, out DstAccount second));
                Assert.Equal("post_recovery_ok", second.Handle);
            });
        }
    }
}
