// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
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
    [Fact]
    public void Recovery_AfterMultiSegmentRolloverAndTornWrite_PreservesCommittedState()
    {
        using InMemoryStorageDevice device = new();
        DeterministicClock clock = new();
        DeterministicRandom random = new(12345UL);

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.PageSizeBytes = 4096;
                opts.MaxWalSegmentBytes = 4096L;
            })
            .UseStorageDevice(device)
            .UseClock(clock)
            .UseRandom(random)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 150; i++)
            {
                int idx = i;
                clock.AdvanceMilliseconds(5);
                _ = db.ExecuteTransaction(tx =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = $"user_{idx}",
                        Balance = idx * 100L
                    });
                });
            }

            // Simulate power loss mid-WAL-frame on commit #151.
            device.ArmTornWrite(persistByteCount: 19);
            _ = Assert.Throws<IOException>(() =>
                db.ExecuteTransaction(tx =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = "user_151",
                        Balance = 15100L
                    });
                }));
        }

        // Reopen against the same simulated device: torn write is truncated and 150 rows remain intact.
        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.PageSizeBytes = 4096;
                opts.MaxWalSegmentBytes = 4096L;
            })
            .UseStorageDevice(device)
            .UseClock(clock)
            .UseRandom(random)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            Assert.Equal(150UL, recovered.CurrentLsn.Value);
            recovered.Read(snap =>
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
            _ = db.ExecuteTransaction(tx =>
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
    public void CreateSnapshot_WithWalPruningAndTrailingCommits_RecoversExactState()
    {
        using InMemoryStorageDevice device = new();

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.PageSizeBytes = 4096;
                opts.MaxWalSegmentBytes = 4096L;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            for (int i = 1; i <= 120; i++)
            {
                int idx = i;
                _ = db.ExecuteTransaction(tx =>
                {
                    _ = tx.Table<ulong, DstAccount>().Insert(new DstAccount
                    {
                        Handle = $"snap_{idx}",
                        Balance = idx
                    });
                });
            }

            LogSequenceNumber snapLsn = db.CreateSnapshot(pruneWalSegments: true);
            Assert.Equal(120UL, snapLsn.Value);

            _ = db.ExecuteTransaction(tx =>
            {
                _ = tx.Table<ulong, DstAccount>().Update(new DstAccount
                {
                    Id = 1UL,
                    Handle = "snap_1_updated",
                    Balance = 9999L
                });
            });
        }

        using (DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
            .Configure(static opts =>
            {
                opts.PageSizeBytes = 4096;
                opts.MaxWalSegmentBytes = 4096L;
            })
            .UseStorageDevice(device)
            .RegisterTable<ulong, DstAccount>()
            .Build())
        {
            Assert.Equal(121UL, recovered.CurrentLsn.Value);
            recovered.Read(snap =>
            {
                Assert.Equal(120, snap.Count<ulong, DstAccount>());
                Assert.True(snap.TryFindByKey<ulong, DstAccount>(1UL, out DstAccount updated));
                Assert.Equal("snap_1_updated", updated.Handle);
                Assert.Equal(9999L, updated.Balance);
            });
        }
    }
}
