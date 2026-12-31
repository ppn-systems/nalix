// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Options;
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
}
