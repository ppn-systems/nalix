// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Security;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

public sealed class DatabaseIssueRegressionTests
{
    private static Bytes32 CreateKey(byte seed)
    {
        Span<byte> raw = stackalloc byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = unchecked((byte)(seed + (i * 17) + 1));
        }

        return new Bytes32(raw);
    }

    private static DatabaseDataSource OpenTestDb(
        string dir,
        bool encrypted,
        Action<DatabaseOptions>? configure = null,
        bool registerExtra = false,
        int schemaVersion = 0)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseDirectory(dir)
            .UseSchemaVersion(schemaVersion);

        if (configure is not null)
        {
            _ = builder.Configure(configure);
        }

        if (encrypted)
        {
            _ = builder.UseEncryption(CreateKey(0x42));
        }

        _ = builder.RegisterTable<IssueMsg>().RegisterTable<IssueCold>();
        if (registerExtra)
        {
            _ = builder.RegisterTable<IssueExtra>();
        }

        return builder.Build();
    }

    private static byte[] ReadFileShared(string path)
    {
        using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[fs.Length];
        int read = 0;
        while (read < bytes.Length)
        {
            int n = fs.Read(bytes, read, bytes.Length - read);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return bytes;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1176_TornLastWalWrite_RecoversAllAcknowledgedRows(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1176_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            string segPath;
            byte[] before;
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted))
            {
                for (ulong i = 1UL; i <= 100UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = new string('a', 100) });
                    });
                }

                segPath = Directory.GetFiles(dir, "wal_*.seg").OrderBy(static p => p, StringComparer.Ordinal).Last();
                before = ReadFileShared(segPath);

                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueMsg { Id = 101UL, Body = new string('b', 3000) });
                });
            }

            byte[] after = File.ReadAllBytes(segPath);
            int firstDiff = 0;
            while (firstDiff < before.Length && before[firstDiff] == after[firstDiff])
            {
                firstDiff++;
            }

            byte[] torn = (byte[])after.Clone();
            int tearOffset = ((firstDiff / 512) + 1) * 512;
            for (int i = tearOffset; i < torn.Length; i++)
            {
                torn[i] = i < before.Length ? before[i] : (byte)0;
            }

            File.WriteAllBytes(segPath, torn);

            using DatabaseDataSource reopened = OpenTestDb(dir, encrypted);
            reopened.Read(static snap =>
            {
                Assert.True(snap.Count<ulong, IssueMsg>() >= 100);
                for (ulong id = 1UL; id <= 100UL; id++)
                {
                    Assert.True(snap.TryFindByKey<ulong, IssueMsg>(id, out IssueMsg row));
                    Assert.Equal(new string('a', 100), row.Body);
                }
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Issue1176_EncryptedWalBlockReordering_OpensCleanlyForEveryBlockCombination()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1176_blocks_{Guid.NewGuid():N}");
        try
        {
            string segPath;
            byte[] before;
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted: true))
            {
                for (ulong i = 1UL; i <= 100UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = new string('a', 100) });
                    });
                }

                segPath = Directory.GetFiles(dir, "wal_*.seg").OrderBy(static p => p, StringComparer.Ordinal).Last();
                before = ReadFileShared(segPath);

                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueMsg { Id = 101UL, Body = new string('b', 3000) });
                });
            }

            byte[] after = File.ReadAllBytes(segPath);
            const int blockSize = 4096;
            int totalBlocks = (after.Length + blockSize - 1) / blockSize;
            List<int> changedBlocks = [];
            for (int b = 0; b < totalBlocks; b++)
            {
                int start = b * blockSize;
                int end = Math.Min(after.Length, start + blockSize);
                bool differs = false;
                for (int i = start; i < end; i++)
                {
                    byte oldByte = i < before.Length ? before[i] : (byte)0;
                    if (after[i] != oldByte)
                    {
                        differs = true;
                        break;
                    }
                }

                if (differs)
                {
                    changedBlocks.Add(b);
                }
            }

            Assert.True(changedBlocks.Count is >= 1 and <= 4);

            int combinations = 1 << changedBlocks.Count;
            for (int mask = 0; mask < combinations; mask++)
            {
                string caseDir = Path.Combine(dir, $"case_{mask}");
                Directory.CreateDirectory(caseDir);
                File.Copy(Path.Combine(dir, "db.vault"), Path.Combine(caseDir, "db.vault"));

                int newLen = after.Length;
                byte[] candidate = new byte[newLen];
                Array.Copy(before, candidate, Math.Min(before.Length, candidate.Length));

                for (int bit = 0; bit < changedBlocks.Count; bit++)
                {
                    if ((mask & (1 << bit)) != 0)
                    {
                        int b = changedBlocks[bit];
                        int start = b * blockSize;
                        int count = Math.Min(blockSize, newLen - start);
                        Array.Copy(after, start, candidate, start, count);
                    }
                }

                // If the final block was not written, simulate an un-extended file too.
                int lastChangedBlock = changedBlocks[^1];
                if ((mask & (1 << (changedBlocks.Count - 1))) == 0 && (lastChangedBlock * blockSize) >= before.Length)
                {
                    Array.Resize(ref candidate, before.Length);
                }

                File.WriteAllBytes(Path.Combine(caseDir, Path.GetFileName(segPath)), candidate);

                using DatabaseDataSource reopened = OpenTestDb(caseDir, encrypted: true);
                reopened.Read(static snap =>
                {
                    Assert.True(snap.Count<ulong, IssueMsg>() >= 100);
                });
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Issue1176_MidSegmentTamperEncryptedWalIdxRebuildAndSnapshotFallback_BehaveAsExpected()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1176_extra_{Guid.NewGuid():N}");
        try
        {
            // 1. Corrupted encrypted .idx rebuilds cleanly; mid-segment WAL tamper still throws
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted: true))
            {
                for (ulong i = 1UL; i <= 5UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = $"msg-{id}" });
                    });
                }
            }

            string idxFile = Directory.GetFiles(dir, "wal_*.idx").Single();
            byte[] idxBytes = File.ReadAllBytes(idxFile);
            idxBytes[idxBytes.Length - 1] ^= 0xFF;
            File.WriteAllBytes(idxFile, idxBytes);

            using (DatabaseDataSource reopened = OpenTestDb(dir, encrypted: true))
            {
                reopened.Read(static snap => Assert.Equal(5, snap.Count<ulong, IssueMsg>()));
            }

            // Mid-segment tamper at byte 130 (inside first record, followed by records 2..5)
            string segFile = Directory.GetFiles(dir, "wal_*.seg").Single();
            byte[] segBytes = File.ReadAllBytes(segFile);
            segBytes[130] ^= 0xFF;
            File.WriteAllBytes(segFile, segBytes);

            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(dir, encrypted: true);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.AuthenticationFailed, ex.ErrorCode);

            // 2. Encrypted snapshot fallback when newest snapshot is corrupted
            string snapDir = Path.Combine(dir, "snap_fallback");
            using (DatabaseDataSource db = OpenTestDb(snapDir, encrypted: true))
            {
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "snap1" }));
                _ = db.CreateSnapshot(pruneWalSegments: false);
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 2UL, Body = "snap2" }));
                _ = db.CreateSnapshot(pruneWalSegments: false);
            }

            string newestSnap = Directory.GetFiles(snapDir, "snap_*.dat").OrderByDescending(static p => p, StringComparer.Ordinal).First();
            byte[] snapBytes = File.ReadAllBytes(newestSnap);
            snapBytes[snapBytes.Length - 5] ^= 0xFF;
            File.WriteAllBytes(newestSnap, snapBytes);

            using DatabaseDataSource recovered = OpenTestDb(snapDir, encrypted: true);
            recovered.Read(static snap =>
            {
                Assert.Equal(2, snap.Count<ulong, IssueMsg>());
                Assert.True(snap.TryFindByKey<ulong, IssueMsg>(1UL, out _));
                Assert.True(snap.TryFindByKey<ulong, IssueMsg>(2UL, out _));
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1177_TieredPageOver256KiB_EvictsAndRecoversCleanly(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1177_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            const string letters = "abcdefghijklmnopqrstuvwxyz0123456789 ";
            static string MakeText(ulong seed)
            {
                Random r = new(unchecked((int)seed));
                return string.Create(500, r, static (c, q) =>
                {
                    for (int i = 0; i < c.Length; i++)
                    {
                        c[i] = letters[q.Next(letters.Length)];
                    }
                });
            }

            Action<DatabaseOptions> configure = static opts => opts.TieredMemoryBudgetBytes = 1L << 16;

            using (DatabaseDataSource db = OpenTestDb(dir, encrypted, configure))
            {
                for (ulong b = 0UL; b < 5UL; b++)
                {
                    _ = db.ExecuteTransaction(b, static (tx, batch) =>
                    {
                        for (ulong i = 1UL; i <= 1000UL; i++)
                        {
                            ulong id = (batch * 1000UL) + i;
                            _ = tx.Insert(new IssueCold { Id = id, Body = MakeText(id) });
                        }
                    });
                }

                Assert.True(db.EvictedPageCount > 0);
            }

            using DatabaseDataSource reopened = OpenTestDb(dir, encrypted, configure);
            reopened.Read(static snap =>
            {
                Assert.Equal(5000, snap.Count<ulong, IssueCold>());
                Assert.True(snap.TryFindByKey<ulong, IssueCold>(1500UL, out IssueCold row));
                Assert.Equal(MakeText(1500UL), row.Body);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1178_TieredCreateSnapshotAfterDeletesEmptyPage_SucceedsAndRecovers(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1178_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            Action<DatabaseOptions> configure = static opts =>
            {
                opts.TieredMemoryBudgetBytes = 1L << 12;
                opts.PageSlotCapacity = 128;
            };

            using (DatabaseDataSource db = OpenTestDb(dir, encrypted, configure))
            {
                for (ulong b = 0UL; b < 6UL; b++)
                {
                    _ = db.ExecuteTransaction(b, static (tx, batch) =>
                    {
                        for (ulong i = 1UL; i <= 200UL; i++)
                        {
                            _ = tx.Insert(new IssueCold
                            {
                                Id = (batch * 200UL) + i,
                                Body = new string('z', 200)
                            });
                        }
                    });
                }

                _ = db.CreateSnapshot();
                _ = db.ExecuteTransaction(static tx =>
                {
                    TableSet<ulong, IssueCold> cold = tx.Table<ulong, IssueCold>();
                    for (ulong i = 1UL; i <= 600UL; i++)
                    {
                        _ = cold.Delete(i);
                    }
                });

                _ = db.CreateSnapshot();
            }

            using DatabaseDataSource reopened = OpenTestDb(dir, encrypted, configure);
            reopened.Read(static snap =>
            {
                Assert.Equal(600, snap.Count<ulong, IssueCold>());
                Assert.False(snap.TryFindByKey<ulong, IssueCold>(1UL, out _));
                Assert.True(snap.TryFindByKey<ulong, IssueCold>(601UL, out _));
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1179_OpeningSameDirectoryTwice_ThrowsIOExceptionAndReleasesOnDispose(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1179_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource first = OpenTestDb(dir, encrypted))
            {
                _ = first.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "from-first" }));

                _ = Assert.Throws<IOException>(() =>
                {
                    using DatabaseDataSource _ = OpenTestDb(dir, encrypted);
                });

                if (encrypted)
                {
                    Assert.True(DatabaseEncryption.VerifyKey(dir, CreateKey(0x42)));
                }
            }

            using DatabaseDataSource second = OpenTestDb(dir, encrypted);
            second.Read(static snap =>
            {
                Assert.Equal(1, snap.Count<ulong, IssueMsg>());
                Assert.True(snap.TryFindByKey<ulong, IssueMsg>(1UL, out IssueMsg msg));
                Assert.Equal("from-first", msg.Body);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Issue1180_DeletedRows_ArePurgedFromWalAndSnapshotsAfterCheckpoints()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1180_{Guid.NewGuid():N}");
        try
        {
            byte[] secretNeedle = "SECRET-TEXT-MUST-BE-PURGED"u8.ToArray();

            using (DatabaseDataSource db = OpenTestDb(dir, encrypted: false))
            {
                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "SECRET-TEXT-MUST-BE-PURGED" });
                });
                _ = db.CreateSnapshot();

                _ = db.ExecuteTransaction(static tx => _ = tx.Table<ulong, IssueMsg>().Delete(1UL));

                for (ulong i = 0UL; i < 3UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, idx) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = 10UL + idx, Body = "x" });
                    });
                    _ = db.CreateSnapshot();
                }
            }

            foreach (string file in Directory.GetFiles(dir))
            {
                byte[] content = File.ReadAllBytes(file);
                Assert.Equal(-1, content.AsSpan().IndexOf(secretNeedle));
            }

            // Also verify immediate single-checkpoint purge using purgeRetainedSnapshots: true
            string immediateDir = Path.Combine(dir, "immediate");
            using (DatabaseDataSource db = OpenTestDb(immediateDir, encrypted: false))
            {
                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "SECRET-TEXT-MUST-BE-PURGED" });
                });
                _ = db.CreateSnapshot();

                _ = db.ExecuteTransaction(static tx => _ = tx.Table<ulong, IssueMsg>().Delete(1UL));
                _ = db.CreateSnapshot(pruneWalSegments: true, purgeRetainedSnapshots: true);
            }

            foreach (string file in Directory.GetFiles(immediateDir))
            {
                byte[] content = File.ReadAllBytes(file);
                Assert.Equal(-1, content.AsSpan().IndexOf(secretNeedle));
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Issue1181_UnregisteredTableOrHigherSchemaVersion_ThrowsDatabaseSchemaMismatchException()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1181_{Guid.NewGuid():N}");
        try
        {
            // 1. Unregistered table in snapshot must fail closed (not silently dropped)
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted: false, registerExtra: true))
            {
                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueExtra { Id = 1UL, Body = "must-not-drop" });
                });
                _ = db.CreateSnapshot();
            }

            _ = Assert.Throws<DatabaseSchemaMismatchException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(dir, encrypted: false, registerExtra: false);
            });

            // 2. Unregistered table in WAL (no snapshot) must also fail closed
            string walOnlyDir = Path.Combine(dir, "wal_only");
            using (DatabaseDataSource db = OpenTestDb(walOnlyDir, encrypted: false, registerExtra: true))
            {
                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueExtra { Id = 2UL, Body = "wal-extra" });
                });
            }

            _ = Assert.Throws<DatabaseSchemaMismatchException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(walOnlyDir, encrypted: false, registerExtra: false);
            });

            // 3. SchemaVersion downgrade protection (with AllowAutomaticSchemaUpgrade = true)
            string versionDir = Path.Combine(dir, "versioned");
            using (DatabaseDataSource db = OpenTestDb(versionDir, encrypted: false, schemaVersion: 2))
            {
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "v2" }));
                _ = db.CreateSnapshot();
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 2UL, Body = "v2-wal" }));
            }

            _ = Assert.Throws<DatabaseSchemaMismatchException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(
                    versionDir,
                    encrypted: false,
                    configure: static opts => opts.AllowAutomaticSchemaUpgrade = true,
                    schemaVersion: 1);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1184_AddingTableColumnOrBumpingSchemaVersionWithoutCheckpoint_RotatesWalAndRecovers(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1184_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            // 1. Add a new table without checkpoint
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted, registerExtra: false, schemaVersion: 1))
            {
                for (ulong i = 1UL; i <= 20UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = $"msg-{id}" });
                    });
                }
            }

            using (DatabaseDataSource db2 = OpenTestDb(dir, encrypted, registerExtra: true, schemaVersion: 2))
            {
                _ = db2.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueExtra { Id = 1UL, Body = "added-table-row" });
                });
            }

            // Old schemaVersion=1 must now be rejected even without checkpoint
            _ = Assert.Throws<DatabaseSchemaMismatchException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(dir, encrypted, registerExtra: true, schemaVersion: 1);
            });

            using (DatabaseDataSource reopened = OpenTestDb(dir, encrypted, registerExtra: true, schemaVersion: 2))
            {
                reopened.Read(static snap =>
                {
                    Assert.Equal(20, snap.Count<ulong, IssueMsg>());
                    Assert.Equal(1, snap.Count<ulong, IssueExtra>());
                    Assert.True(snap.TryFindByKey<ulong, IssueExtra>(1UL, out IssueExtra extra));
                    Assert.Equal("added-table-row", extra.Body);
                });
            }

            // 2. Add a new column on existing table with EnableAutomaticSchemaUpgrade without checkpoint
            string colDir = Path.Combine(dir, "col_evo");
            using (DatabaseDataSource db1 = new DatabaseDataSourceBuilder()
                .UseDirectory(colDir)
                .RegisterTable<IssueMsg>()
                .Build())
            {
                _ = db1.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "v1-row" }));
            }

            using (DatabaseDataSource db2 = new DatabaseDataSourceBuilder()
                .UseDirectory(colDir)
                .EnableAutomaticSchemaUpgrade(true)
                .RegisterTable<IssueMsgV2>()
                .Build())
            {
                _ = db2.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueMsgV2 { Id = 2UL, Body = "v2-row", Tag = "custom" });
                });
            }

            using DatabaseDataSource reopenedCol = new DatabaseDataSourceBuilder()
                .UseDirectory(colDir)
                .EnableAutomaticSchemaUpgrade(true)
                .RegisterTable<IssueMsgV2>()
                .Build();

            reopenedCol.Read(static snap =>
            {
                Assert.Equal(2, snap.Count<ulong, IssueMsgV2>());
                Assert.True(snap.TryFindByKey<ulong, IssueMsgV2>(1UL, out IssueMsgV2 r1));
                Assert.Equal("default-tag", r1.Tag);
                Assert.True(snap.TryFindByKey<ulong, IssueMsgV2>(2UL, out IssueMsgV2 r2));
                Assert.Equal("custom", r2.Tag);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Issue1185_ConcurrentEncryptedOpen_RefusedOpenerNeverCorruptsVaultOrData()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1185_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key = CreateKey(0x51);

            // Case 1: Two concurrent openers on an empty encrypted directory
            for (int trial = 0; trial < 5; trial++)
            {
                string trialDir = Path.Combine(dir, $"empty_{trial}");
                using Barrier barrier = new(2);
                DatabaseDataSource? winner = null;
                Exception? loserEx = null;
                Lock gate = new();

                Task[] tasks = new Task[2];
                for (int t = 0; t < 2; t++)
                {
                    tasks[t] = Task.Run(() =>
                    {
                        barrier.SignalAndWait();
                        try
                        {
                            DatabaseDataSource opened = OpenTestDb(trialDir, encrypted: true);
                            lock (gate)
                            {
                                winner = opened;
                            }
                        }
                        catch (IOException ex)
                        {
                            lock (gate)
                            {
                                loserEx = ex;
                            }
                        }
                    });
                }

                await Task.WhenAll(tasks);
                Assert.NotNull(winner);
                Assert.NotNull(loserEx);

                using (winner!)
                {
                    _ = winner.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "winner" }));
                }

                using DatabaseDataSource reopened = OpenTestDb(trialDir, encrypted: true);
                reopened.Read(static snap =>
                {
                    Assert.Equal(1, snap.Count<ulong, IssueMsg>());
                    Assert.True(snap.TryFindByKey<ulong, IssueMsg>(1UL, out IssueMsg msg));
                    Assert.Equal("winner", msg.Body);
                });
            }

            // Case 2: Concurrent EncryptInPlace conversion
            string convDir = Path.Combine(dir, "conv");
            using (DatabaseDataSource plain = OpenTestDb(convDir, encrypted: false))
            {
                _ = plain.ExecuteTransaction(static tx =>
                {
                    for (ulong i = 1UL; i <= 50UL; i++)
                    {
                        _ = tx.Insert(new IssueMsg { Id = i, Body = $"plain-{i}" });
                    }
                });
            }

            using Barrier convBarrier = new(2);
            DatabaseDataSource? convWinner = null;
            Exception? convLoserEx = null;
            Lock convGate = new();

            Task[] convTasks = new Task[2];
            for (int t = 0; t < 2; t++)
            {
                convTasks[t] = Task.Run(() =>
                {
                    convBarrier.SignalAndWait();
                    try
                    {
                        DatabaseDataSource opened = new DatabaseDataSourceBuilder()
                            .UseDirectory(convDir)
                            .UseEncryption(key, static enc => enc.PlaintextPolicy = DatabasePlaintextPolicy.EncryptInPlace)
                            .RegisterTable<IssueMsg>()
                            .Build();
                        lock (convGate)
                        {
                            convWinner = opened;
                        }
                    }
                    catch (IOException ex)
                    {
                        lock (convGate)
                        {
                            convLoserEx = ex;
                        }
                    }
                });
            }

            await Task.WhenAll(convTasks);
            Assert.NotNull(convWinner);
            Assert.NotNull(convLoserEx);

            using (convWinner!)
            {
                _ = convWinner.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 51UL, Body = "after-conv" }));
            }

            using DatabaseDataSource convReopened = new DatabaseDataSourceBuilder()
                .UseDirectory(convDir)
                .UseEncryption(key)
                .RegisterTable<IssueMsg>()
                .Build();
            convReopened.Read(static snap => Assert.Equal(51, snap.Count<ulong, IssueMsg>()));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Issue1186_ByteArrayOver1MiB_CommitsAndReopensCleanly(bool encrypted, bool withSnapshot)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1186_{encrypted}_{withSnapshot}_{Guid.NewGuid():N}");
        try
        {
            byte[] largePayload = new byte[1_048_577];
            largePayload[0] = 0xAA;
            largePayload[500_000] = 0xBB;
            largePayload[^1] = 0xCC;

            static DatabaseDataSource OpenBlobDb(string path, bool enc)
            {
                DatabaseDataSourceBuilder b = new DatabaseDataSourceBuilder()
                    .UseDirectory(path)
                    .RegisterTable<IssueMsg>()
                    .RegisterTable<IssueBlobRow>();
                if (enc)
                {
                    _ = b.UseEncryption(CreateKey(0x61));
                }

                return b.Build();
            }

            using (DatabaseDataSource db = OpenBlobDb(dir, encrypted))
            {
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "ok" }));
                _ = db.ExecuteTransaction(largePayload, static (tx, data) =>
                {
                    _ = tx.Insert(new IssueBlobRow { Id = 1UL, Data = data });
                });

                if (withSnapshot)
                {
                    _ = db.CreateSnapshot();
                }
            }

            using DatabaseDataSource reopened = OpenBlobDb(dir, encrypted);
            reopened.Read(snap =>
            {
                Assert.True(snap.TryFindByKey<ulong, IssueMsg>(1UL, out _));
                Assert.True(snap.TryFindByKey<ulong, IssueBlobRow>(1UL, out IssueBlobRow blob));
                Assert.Equal(largePayload.Length, blob.Data.Length);
                Assert.Equal(largePayload[0], blob.Data[0]);
                Assert.Equal(largePayload[500_000], blob.Data[500_000]);
                Assert.Equal(largePayload[^1], blob.Data[^1]);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1187_DamageInsideLastWalSegment_ThrowsAndPreservesFile(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1187_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted))
            {
                for (ulong i = 1UL; i <= 60UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = new string((char)('a' + (id % 26)), 80) });
                    });
                }
            }

            string segPath = Directory.GetFiles(dir, "wal_*.seg").Single();
            byte[] original = File.ReadAllBytes(segPath);

            // Corrupt near the middle of the segment (around 45% offset), leaving records 40..60 intact
            byte[] damaged = (byte[])original.Clone();
            int midOffset = original.Length / 2;
            Array.Clear(damaged, midOffset, 100);
            File.WriteAllBytes(segPath, damaged);

            if (encrypted)
            {
                DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
                {
                    using DatabaseDataSource _ = OpenTestDb(dir, encrypted: true);
                });
                Assert.Equal(DatabaseEncryptionErrorCode.AuthenticationFailed, ex.ErrorCode);
            }
            else
            {
                _ = Assert.Throws<DatabaseCorruptionException>(() =>
                {
                    using DatabaseDataSource _ = OpenTestDb(dir, encrypted: false);
                });
            }

            // Original damaged file must NOT be silently truncated
            Assert.Equal(damaged.Length, new FileInfo(segPath).Length);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1188_CorruptedNewestSnapshotAfterNormalCheckpoint_FallsBackToOlderRetainedSnapshot(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1188_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted))
            {
                for (ulong i = 1UL; i <= 20UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) => _ = tx.Insert(new IssueMsg { Id = id, Body = $"r{id}" }));
                }

                _ = db.CreateSnapshot();

                for (ulong i = 21UL; i <= 40UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) => _ = tx.Insert(new IssueMsg { Id = id, Body = $"r{id}" }));
                }

                _ = db.CreateSnapshot();

                for (ulong i = 41UL; i <= 45UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) => _ = tx.Insert(new IssueMsg { Id = id, Body = $"r{id}" }));
                }
            }

            string newestSnap = Directory.GetFiles(dir, "snap_*.dat")
                .OrderByDescending(static p => p, StringComparer.Ordinal)
                .First();
            byte[] snapBytes = File.ReadAllBytes(newestSnap);
            snapBytes[snapBytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(newestSnap, snapBytes);

            using DatabaseDataSource recovered = OpenTestDb(dir, encrypted);
            recovered.Read(static snap => Assert.Equal(45, snap.Count<ulong, IssueMsg>()));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1189_MissingFirstOrMiddleWalSegment_ThrowsDatabaseCorruptionException(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1189_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            Action<DatabaseOptions> configure = static opts => opts.MaxWalSegmentBytes = 4096L;
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted, configure))
            {
                for (ulong i = 1UL; i <= 200UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = new string('x', 80) });
                    });
                }
            }

            string[] segs = Directory.GetFiles(dir, "wal_*.seg").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
            Assert.True(segs.Length >= 3);

            // Delete middle segment
            string middleCopyDir = Path.Combine(dir, "missing_mid");
            Directory.CreateDirectory(middleCopyDir);
            foreach (string f in Directory.GetFiles(dir))
            {
                File.Copy(f, Path.Combine(middleCopyDir, Path.GetFileName(f)));
            }

            File.Delete(Path.Combine(middleCopyDir, Path.GetFileName(segs[1])));
            _ = Assert.Throws<DatabaseCorruptionException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(middleCopyDir, encrypted, configure);
            });

            // Delete first segment
            File.Delete(segs[0]);
            _ = Assert.Throws<DatabaseCorruptionException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(dir, encrypted, configure);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Issue1190_EncryptedAppendCutShortByDiskErrorThenNextSegmentStarts_ReopensCleanly()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x90);

        using (CipherStorageDevice cipher = new(inner, key, ownsInnerDevice: false))
        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(cipher)
            .Configure(static opts => opts.MaxWalSegmentBytes = 8192L)
            .RegisterTable<IssueMsg>()
            .Build())
        {
            for (ulong i = 1UL; i <= 15UL; i++)
            {
                _ = db.ExecuteTransaction(i, static (tx, id) =>
                {
                    _ = tx.Insert(new IssueMsg { Id = id, Body = new string('a', 300) });
                });
            }

            inner.ArmTornWrite(128);
            _ = Assert.Throws<IOException>(() =>
                db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueMsg { Id = 16UL, Body = new string('b', 4000) });
                }));

            // Subsequent large commit forces rollover to a new WAL segment
            _ = db.ExecuteTransaction(static tx =>
            {
                _ = tx.Insert(new IssueMsg { Id = 17UL, Body = new string('c', 12000) });
            });
        }

        using CipherStorageDevice cipher2 = new(inner, key, ownsInnerDevice: false);
        using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(cipher2)
            .Configure(static opts => opts.MaxWalSegmentBytes = 8192L)
            .RegisterTable<IssueMsg>()
            .Build();

        reopened.Read(static snap =>
        {
            Assert.Equal(16, snap.Count<ulong, IssueMsg>());
            Assert.False(snap.TryFindByKey<ulong, IssueMsg>(16UL, out _));
            Assert.True(snap.TryFindByKey<ulong, IssueMsg>(17UL, out _));
        });
    }

    [Theory]
    [InlineData(false, 40)]
    [InlineData(false, 4096)]
    [InlineData(true, 40)]
    [InlineData(true, 4096)]
    public void Issue1191_ZeroFilledNewLastWalSegment_IsIgnoredAndRecovers(bool encrypted, int zeroByteCount)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1191_{encrypted}_{zeroByteCount}_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted))
            {
                for (ulong i = 1UL; i <= 40UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = $"ok-{id}" });
                    });
                }
            }

            string zeroSeg = Path.Combine(dir, "wal_00000000000000000041.seg");
            File.WriteAllBytes(zeroSeg, new byte[zeroByteCount]);

            using DatabaseDataSource reopened = OpenTestDb(dir, encrypted);
            reopened.Read(static snap => Assert.Equal(40, snap.Count<ulong, IssueMsg>()));
            Assert.False(File.Exists(zeroSeg));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Issue1192_BufferedModeDamagedUnflushedRecordFollowedByCompleteRecord_RecoversFlushedCommits(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1192_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            Action<DatabaseOptions> configure = static opts =>
            {
                opts.SyncMode = WalSyncMode.Buffered;
                opts.WalFlushIntervalMs = 0;
            };

            long flushedEnd;
            string segPath;
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted, configure))
            {
                for (ulong i = 1UL; i <= 10UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = new string('f', 6000) });
                    });
                }

                db.FlushWal();
                segPath = Directory.GetFiles(dir, "wal_*.seg").Single();
                flushedEnd = new FileInfo(segPath).Length;

                for (ulong i = 11UL; i <= 16UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = new string('u', 6000) });
                    });
                }
            }

            // Damage unflushed record 11 right after flushedEnd, leaving records 12..16 intact
            byte[] bytes = File.ReadAllBytes(segPath);
            int damageStart = checked((int)flushedEnd + 64);
            Assert.True(damageStart + 512 < bytes.Length);
            Array.Clear(bytes, damageStart, 512);
            File.WriteAllBytes(segPath, bytes);

            using DatabaseDataSource reopened = OpenTestDb(dir, encrypted, configure);
            reopened.Read(static snap =>
            {
                Assert.Equal(10, snap.Count<ulong, IssueMsg>());
                for (ulong id = 1UL; id <= 10UL; id++)
                {
                    Assert.True(snap.TryFindByKey<ulong, IssueMsg>(id, out _));
                }
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_WhenWalSegmentRenamedToDifferentBaseLsn_ThrowsDatabaseCorruptionException(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_walrename_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            Action<DatabaseOptions> configure = static opts => opts.MaxWalSegmentBytes = 4096L;
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted, configure))
            {
                for (ulong i = 1UL; i <= 80UL; i++)
                {
                    _ = db.ExecuteTransaction(i, static (tx, id) =>
                    {
                        _ = tx.Insert(new IssueMsg { Id = id, Body = new string('r', 80) });
                    });
                }
            }

            string[] segs = Directory.GetFiles(dir, "wal_*.seg").OrderBy(static p => p, StringComparer.Ordinal).ToArray();
            Assert.True(segs.Length >= 2);

            string renamed = Path.Combine(dir, "wal_00000000000000099999.seg");
            File.Move(segs[^1], renamed);
            string idx = Path.ChangeExtension(segs[^1], ".idx");
            if (File.Exists(idx))
            {
                File.Delete(idx);
            }

            _ = Assert.Throws<DatabaseCorruptionException>(() =>
            {
                using DatabaseDataSource _ = OpenTestDb(dir, encrypted, configure);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Issue1193_TieredMemoryBudgetWithStringAndByteArrayColumns_EvictsPagesUnderBudget()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1193_{Guid.NewGuid():N}");
        try
        {
            const long budget = 4L * 1024L * 1024L;
            using DatabaseDataSource db = OpenTestDb(dir, encrypted: false, static opts => opts.TieredMemoryBudgetBytes = budget);

            string payload = new('m', 500);
            for (ulong b = 0UL; b < 10UL; b++)
            {
                _ = db.ExecuteTransaction((b, payload), static (tx, state) =>
                {
                    for (ulong i = 1UL; i <= 1000UL; i++)
                    {
                        ulong id = (state.b * 1000UL) + i;
                        _ = tx.Insert(new IssueCold { Id = id, Body = state.payload });
                    }
                });
            }

            Assert.True(db.EvictedPageCount > 0);
            Assert.True(db.TieredResidentBytes <= budget);

            db.Read(static snap =>
            {
                Assert.Equal(10_000, snap.Count<ulong, IssueCold>());
                Assert.True(snap.TryFindByKey<ulong, IssueCold>(1UL, out IssueCold first));
                Assert.Equal(500, first.Body.Length);
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Recovery_AfterRolloverPreambleWriteFails_LeavesNoStraySegmentAndReopens()
    {
        using InMemoryStorageDevice device = new();

        static DatabaseDataSource Open(InMemoryStorageDevice device) => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static opts => opts.MaxWalSegmentBytes = 4096L)
            .RegisterTable<IssueMsg>()
            .Build();

        using (DatabaseDataSource db = Open(device))
        {
            _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 1UL, Body = "a" }));

            // The large row forces a rollover; tear the new segment's preamble write.
            device.ArmTornWrite(10);
            _ = Assert.Throws<IOException>(() =>
                db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 2UL, Body = new string('b', 5000) })));

            _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 3UL, Body = "c" }));
            _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new IssueMsg { Id = 4UL, Body = new string('d', 5000) }));
        }

        using DatabaseDataSource reopened = Open(device);
        reopened.Read(static snap =>
        {
            Assert.Equal(3, snap.Count<ulong, IssueMsg>());
            Assert.False(snap.TryFindByKey<ulong, IssueMsg>(2UL, out _));
            Assert.True(snap.TryFindByKey<ulong, IssueMsg>(4UL, out _));
        });
    }

    [Fact]
    public void Recovery_MultiRowWalUpdateOfTieredRows_KeepsTieredResidentBytesInSync()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_walbatchresident_{Guid.NewGuid():N}");
        try
        {
            static void Configure(DatabaseOptions opts) => opts.TieredMemoryBudgetBytes = 1L << 30;

            long live;
            using (DatabaseDataSource db = OpenTestDb(dir, encrypted: false, Configure))
            {
                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new IssueCold { Id = 1UL, Body = string.Empty });
                    _ = tx.Insert(new IssueCold { Id = 2UL, Body = string.Empty });
                });

                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Update(new IssueCold { Id = 1UL, Body = new string('x', 200_000) });
                    _ = tx.Update(new IssueCold { Id = 2UL, Body = new string('x', 200_000) });
                });

                live = db.TieredResidentBytes;
            }

            using DatabaseDataSource reopened = OpenTestDb(dir, encrypted: false, Configure);
            Assert.Equal(0L, reopened.EvictedPageCount);
            Assert.Equal(live, reopened.TieredResidentBytes);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
