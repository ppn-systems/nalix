// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Security;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Security;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests.Storage;

public sealed class CipherStorageDeviceTests
{
    private static Bytes32 CreateKey(byte seed)
    {
        Span<byte> raw = stackalloc byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = unchecked((byte)(seed + (i * 13) + 1));
        }

        return new Bytes32(raw);
    }

    [Fact]
    public void WriteAt_AcrossPageBoundariesAndSparseOffsets_RoundTripsExactPlaintext()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x11);
        using CipherStorageDevice cipher = new(inner, key);

        int[] lengths = [0, 1, 4095, 4096, 4097, 100 * 1024];
        for (int caseIndex = 0; caseIndex < lengths.Length; caseIndex++)
        {
            int len = lengths[caseIndex];
            string fileName = $"case_{caseIndex}.dat";
            byte[] expected = new byte[len];
            for (int i = 0; i < len; i++)
            {
                expected[i] = unchecked((byte)((i * 31) ^ caseIndex));
            }

            using (IStorageFile file = cipher.OpenFile(fileName, writable: true, truncate: true))
            {
                file.WriteAt(0L, expected);
                file.Flush(flushToDisk: true);
                Assert.Equal(len, file.Length);
            }

            using (IStorageFile reopened = cipher.OpenFile(fileName, writable: false))
            {
                Assert.Equal(len, reopened.Length);
                byte[] actual = new byte[len];
                int read = reopened.ReadAt(0L, actual);
                Assert.Equal(len, read);
                Assert.Equal(expected, actual);
            }
        }

        // Random-access overwrite + sparse write past EOF
        using (IStorageFile sparse = cipher.OpenFile("sparse.dat", writable: true, truncate: true))
        {
            sparse.WriteAt(0L, "Header00"u8);
            sparse.WriteAt(9000L, "Tail9000"u8);
            sparse.WriteAt(2L, "XX"u8);
            Assert.Equal(9008L, sparse.Length);
        }

        using (IStorageFile verify = cipher.OpenFile("sparse.dat", writable: false))
        {
            byte[] head = new byte[8];
            Assert.Equal(8, verify.ReadAt(0L, head));
            Assert.Equal("HeXXer00"u8.ToArray(), head);

            byte[] gap = new byte[128];
            Assert.Equal(128, verify.ReadAt(4500L, gap));
            Assert.All(gap, static b => Assert.Equal((byte)0, b));

            byte[] tail = new byte[8];
            Assert.Equal(8, verify.ReadAt(9000L, tail));
            Assert.Equal("Tail9000"u8.ToArray(), tail);
        }
    }

    [Fact]
    public void SetLength_WhenShrinkingAndReExtending_ZeroesTruncatedTailBytes()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x22);
        using CipherStorageDevice cipher = new(inner, key);

        using (IStorageFile file = cipher.OpenFile("shrink.dat", writable: true, truncate: true))
        {
            byte[] secret = new byte[5000];
            Array.Fill(secret, (byte)0xA7);
            file.WriteAt(0L, secret);
            file.SetLength(100L);
            Assert.Equal(100L, file.Length);

            file.SetLength(5000L);
            Assert.Equal(5000L, file.Length);

            byte[] readBack = new byte[5000];
            Assert.Equal(5000, file.ReadAt(0L, readBack));
            for (int i = 0; i < 100; i++)
            {
                Assert.Equal((byte)0xA7, readBack[i]);
            }

            for (int i = 100; i < 5000; i++)
            {
                Assert.Equal((byte)0, readBack[i]);
            }
        }
    }

    [Fact]
    public void MoveFile_FromTempToFinalName_DecryptsCleanlyAndHidesVaultFromListFiles()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x33);
        using CipherStorageDevice cipher = new(inner, key);

        using (IStorageFile tmp = cipher.OpenFile("snap_0001.tmp", writable: true, truncate: true))
        {
            tmp.WriteAt(0L, "SnapshotPayload"u8);
        }

        cipher.MoveFile("snap_0001.tmp", "snap_0001.dat", overwrite: true);

        Assert.False(cipher.FileExists("snap_0001.tmp"));
        Assert.True(cipher.FileExists("snap_0001.dat"));
        Assert.False(cipher.FileExists(DatabaseVaultFile.VaultFileName));
        Assert.DoesNotContain(DatabaseVaultFile.VaultFileName, cipher.ListFiles());
        Assert.Contains("snap_0001.dat", cipher.ListFiles());

        using IStorageFile finalFile = cipher.OpenFile("snap_0001.dat", writable: false);
        byte[] buf = new byte[15];
        Assert.Equal(15, finalFile.ReadAt(0L, buf));
        Assert.Equal("SnapshotPayload"u8.ToArray(), buf);

        cipher.DeleteFile("snap_0001.dat");
        Assert.False(cipher.FileExists("snap_0001.dat"));
    }

    [Fact]
    public void OpenFile_WhenReadingRawBackingBytes_NeverExposesPlaintext()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x44);
        using CipherStorageDevice cipher = new(inner, key);

        const string secretMarker = "SUPER_SECRET_NX_CONVERSATION_TOKEN_987654321";
        using (IStorageFile file = cipher.OpenFile("wal_00000000000000000001.seg", writable: true, truncate: true))
        {
            byte[] data = Encoding.UTF8.GetBytes(secretMarker);
            file.WriteAt(0L, data);
            file.Flush(flushToDisk: true);
        }

        using IStorageFile rawFile = inner.OpenFile("wal_00000000000000000001.seg", writable: false);
        byte[] rawBytes = new byte[rawFile.Length];
        _ = rawFile.ReadAt(0L, rawBytes);

        byte[] needle = Encoding.UTF8.GetBytes(secretMarker);
        Assert.Equal(-1, rawBytes.AsSpan().IndexOf(needle));
    }

    [Fact]
    public void Constructor_WithWrongMasterKey_ThrowsInvalidKeyException()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 rightKey = CreateKey(0x55);
        Bytes32 wrongKey = CreateKey(0x56);

        using (CipherStorageDevice _ = new(inner, rightKey))
        {
        }

        DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
        {
            using CipherStorageDevice _ = new(inner, wrongKey);
        });

        Assert.Equal(DatabaseEncryptionErrorCode.InvalidKey, ex.ErrorCode);
    }

    [Fact]
    public void Build_EncryptedDirectoryWithoutKey_ThrowsKeyRequiredException()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_enc_nokey_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key = CreateKey(0x66);
            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key)
                .RegisterTable<AllTypesRow>()
                .Build())
            {
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new AllTypesRow { Id = 1UL, Int32Val = 42 }));
            }

            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using DatabaseDataSource _ = new DatabaseDataSourceBuilder()
                    .UseDirectory(tempDir)
                    .RegisterTable<AllTypesRow>()
                    .Build();
            });

            Assert.Equal(DatabaseEncryptionErrorCode.KeyRequired, ex.ErrorCode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Build_PlaintextDirectoryWithRejectPolicy_ThrowsPlaintextMigrationRequiredException()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_enc_reject_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
                .RegisterTable<AllTypesRow>()
                .Build())
            {
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new AllTypesRow { Id = 10UL, Int32Val = 100 }));
            }

            Bytes32 key = CreateKey(0x77);
            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using DatabaseDataSource _ = new DatabaseDataSourceBuilder()
                    .UseDirectory(tempDir)
                    .UseEncryption(key)
                    .RegisterTable<AllTypesRow>()
                    .Build();
            });

            Assert.Equal(DatabaseEncryptionErrorCode.PlaintextMigrationRequired, ex.ErrorCode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Build_PlaintextDirectoryWithEncryptInPlacePolicy_MigratesWalSnapshotAndBlobs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_enc_mig_{Guid.NewGuid():N}");
        try
        {
            BlobId blobId;
            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .Configure(static opts =>
                {
                    opts.SyncMode = WalSyncMode.FlushPerCommit;
                    opts.CheckpointOnDispose = true;
                })
                .RegisterTable<AllTypesRow>()
                .Build())
            {
                blobId = db.Files.Put("Plaintext-Blob-Data"u8, "plain.txt", compress: false);
                _ = db.ExecuteTransaction(blobId, static (tx, bid) =>
                {
                    _ = tx.Insert(new AllTypesRow { Id = 1UL, Int32Val = 999, BlobVal = bid, StringVal = "PlaintextSecretRow" });
                });
            }

            Bytes32 key = CreateKey(0x88);
            using (DatabaseDataSource migrated = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key, static enc => enc.PlaintextPolicy = DatabasePlaintextPolicy.EncryptInPlace)
                .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
                .RegisterTable<AllTypesRow>()
                .Build())
            {
                Assert.True(migrated.IsEncrypted);
                migrated.Read(snap =>
                {
                    Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(1UL, out AllTypesRow row));
                    Assert.Equal(999, row.Int32Val);
                    Assert.Equal("PlaintextSecretRow", row.StringVal);
                });

                using BufferLease lease = migrated.Files.ReadLease(blobId);
                Assert.Equal("Plaintext-Blob-Data"u8.ToArray(), lease.Span.ToArray());
            }

            // Reopen with Reject policy (default) now that db.vault exists
            using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key)
                .RegisterTable<AllTypesRow>()
                .Build();

            reopened.Read(static snap =>
            {
                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(1UL, out AllTypesRow row));
                Assert.Equal(999, row.Int32Val);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Constructor_WithLeftoverMigrationTempFiles_RecoversValidAndDeletesInvalid()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x91);

        using (CipherStorageDevice initial = new(inner, key))
        {
            using IStorageFile f = initial.OpenFile("valid.dat", writable: true, truncate: true);
            f.WriteAt(0L, "OriginalValue"u8);
        }

        // Simulate Phase 1 crash leftover (corrupted/incomplete .encmig.tmp) + Phase 3 crash leftover (valid .encmig.tmp)
        using (IStorageFile invalidTmp = inner.OpenFile("valid.dat" + DatabaseVaultFile.MigrationTempSuffix, writable: true, truncate: true))
        {
            invalidTmp.WriteAt(0L, "GarbagePartialHeader"u8);
        }

        // Reopen: invalid .encmig.tmp must be deleted while original valid.dat remains intact
        using (CipherStorageDevice recovered1 = new(inner, key))
        {
            Assert.False(inner.FileExists("valid.dat" + DatabaseVaultFile.MigrationTempSuffix));
            using (IStorageFile f = recovered1.OpenFile("valid.dat", writable: false))
            {
                byte[] buf = new byte[13];
                Assert.Equal(13, f.ReadAt(0L, buf));
                Assert.Equal("OriginalValue"u8.ToArray(), buf);
            }

            // Rotate key with reencryptFiles = true, then copy valid.dat as a simulated Phase 3 leftover
            recovered1.RotateMasterKey(key, reencryptFiles: true);
        }

        // Copy valid.dat's new ciphertext into another.dat.encmig.tmp to simulate Phase 3 interruption
        using (IStorageFile src = inner.OpenFile("valid.dat", writable: false))
        {
            byte[] raw = new byte[src.Length];
            _ = src.ReadAt(0L, raw);
            using IStorageFile dst = inner.OpenFile("promoted.dat" + DatabaseVaultFile.MigrationTempSuffix, writable: true, truncate: true);
            dst.WriteAt(0L, raw);
        }

        using (CipherStorageDevice recovered2 = new(inner, key))
        {
            Assert.True(recovered2.FileExists("promoted.dat"));
            Assert.False(inner.FileExists("promoted.dat" + DatabaseVaultFile.MigrationTempSuffix));
            using IStorageFile f = recovered2.OpenFile("promoted.dat", writable: false);
            byte[] buf = new byte[13];
            Assert.Equal(13, f.ReadAt(0L, buf));
            Assert.Equal("OriginalValue"u8.ToArray(), buf);
        }
    }

    [Fact]
    public void ReadAt_WhenCiphertextOrHeaderCorrupted_ThrowsAuthenticationFailedOrCorruptedHeader()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0xA1);

        using (CipherStorageDevice cipher = new(inner, key))
        {
            using IStorageFile file = cipher.OpenFile("tamper.dat", writable: true, truncate: true);
            file.WriteAt(0L, "AuthenticatedDataPayload"u8);
        }

        // Corrupt a byte inside the encrypted page (past 128-byte header)
        inner.CorruptFileByte("tamper.dat", EncryptedFileHeader.FileHeaderSize + 30L, 0xFF);

        using (CipherStorageDevice cipher = new(inner, key))
        {
            using IStorageFile file = cipher.OpenFile("tamper.dat", writable: false);
            byte[] buf = new byte[24];
            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() => _ = file.ReadAt(0L, buf));
            Assert.Equal(DatabaseEncryptionErrorCode.AuthenticationFailed, ex.ErrorCode);
        }

        // Corrupt a byte inside the encrypted file header
        inner.CorruptFileByte("tamper.dat", 40L, 0xFF);
        using (CipherStorageDevice cipher = new(inner, key))
        {
            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using IStorageFile _ = cipher.OpenFile("tamper.dat", writable: false);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.AuthenticationFailed, ex.ErrorCode);
        }
    }

    [Fact]
    public void ReadAt_WhenPagesSwappedOnBackingDevice_ThrowsAuthenticationFailed()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0xB2);
        int physicalPageSize = DatabaseEncryptionOptions.DefaultPageSize + EncryptionKeyGuards.GetEnvelopeOverhead(CipherSuiteType.Chacha20Poly1305);

        using (CipherStorageDevice cipher = new(inner, key))
        {
            using IStorageFile file = cipher.OpenFile("swap.dat", writable: true, truncate: true);
            byte[] twoPages = new byte[DatabaseEncryptionOptions.DefaultPageSize * 2];
            Array.Fill(twoPages, (byte)0x31, 0, DatabaseEncryptionOptions.DefaultPageSize);
            Array.Fill(twoPages, (byte)0x32, DatabaseEncryptionOptions.DefaultPageSize, DatabaseEncryptionOptions.DefaultPageSize);
            file.WriteAt(0L, twoPages);
        }

        // Swap raw ciphertext slots for page 0 and page 1
        using (IStorageFile raw = inner.OpenFile("swap.dat", writable: true))
        {
            byte[] p0 = new byte[physicalPageSize];
            byte[] p1 = new byte[physicalPageSize];
            _ = raw.ReadAt(EncryptedFileHeader.FileHeaderSize, p0);
            _ = raw.ReadAt(EncryptedFileHeader.FileHeaderSize + physicalPageSize, p1);
            raw.WriteAt(EncryptedFileHeader.FileHeaderSize, p1);
            raw.WriteAt(EncryptedFileHeader.FileHeaderSize + physicalPageSize, p0);
        }

        using (CipherStorageDevice cipher = new(inner, key))
        {
            using IStorageFile file = cipher.OpenFile("swap.dat", writable: false);
            byte[] buf = new byte[64];
            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() => _ = file.ReadAt(0L, buf));
            Assert.Equal(DatabaseEncryptionErrorCode.AuthenticationFailed, ex.ErrorCode);
        }
    }

    [Fact]
    public void RotateMasterKey_WithoutReencrypt_RewrapsVaultAndRejectsOldKey()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key1 = CreateKey(0xC1);
        Bytes32 key2 = CreateKey(0xC2);

        using (CipherStorageDevice cipher = new(inner, key1))
        {
            using (IStorageFile file = cipher.OpenFile("data.dat", writable: true, truncate: true))
            {
                file.WriteAt(0L, "RotatedKeyPayload"u8);
            }

            Assert.Equal(1UL, cipher.KeyGeneration);
            cipher.RotateMasterKey(key2, reencryptFiles: false);
            Assert.Equal(2UL, cipher.KeyGeneration);
        }

        DatabaseEncryptionException oldEx = Assert.Throws<DatabaseEncryptionException>(() =>
        {
            using CipherStorageDevice _ = new(inner, key1);
        });
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidKey, oldEx.ErrorCode);

        using CipherStorageDevice reopened = new(inner, key2);
        Assert.Equal(2UL, reopened.KeyGeneration);
        using IStorageFile readBack = reopened.OpenFile("data.dat", writable: false);
        byte[] buf = new byte[17];
        Assert.Equal(17, readBack.ReadAt(0L, buf));
        Assert.Equal("RotatedKeyPayload"u8.ToArray(), buf);
    }

    [Fact]
    public void RotateEncryptionKey_WithReencryptFilesOnline_ReencryptsWalSnapshotsAndBlobs()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_rekey_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key1 = CreateKey(0xD1);
            Bytes32 key2 = CreateKey(0xD2);
            BlobId blobId;

            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key1)
                .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
                .RegisterTable<AllTypesRow>()
                .Build())
            {
                blobId = db.Files.Put("OnlineRekeyBlob"u8, "rekey.bin", compress: false);
                _ = db.ExecuteTransaction(blobId, static (tx, bid) =>
                {
                    _ = tx.Insert(new AllTypesRow { Id = 1UL, Int32Val = 111, BlobVal = bid });
                });

                _ = db.CreateSnapshot(pruneWalSegments: false);

                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new AllTypesRow { Id = 2UL, Int32Val = 222 });
                });

                db.RotateEncryptionKey(key2, reencryptFiles: true);

                // Continue writing after online re-key
                _ = db.ExecuteTransaction(static tx =>
                {
                    _ = tx.Insert(new AllTypesRow { Id = 3UL, Int32Val = 333 });
                });
            }

            Assert.False(DatabaseEncryption.VerifyKey(tempDir, key1));
            Assert.True(DatabaseEncryption.VerifyKey(tempDir, key2));

            using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key2)
                .RegisterTable<AllTypesRow>()
                .Build();

            reopened.Read(static snap =>
            {
                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(1UL, out AllTypesRow r1));
                Assert.Equal(111, r1.Int32Val);
                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(2UL, out AllTypesRow r2));
                Assert.Equal(222, r2.Int32Val);
                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(3UL, out AllTypesRow r3));
                Assert.Equal(333, r3.Int32Val);
            });

            using BufferLease lease = reopened.Files.ReadLease(blobId);
            Assert.Equal("OnlineRekeyBlob"u8.ToArray(), lease.Span.ToArray());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void OpenFile_WithSalsa20Poly1305AndCustomPageSize_ReopensFromVaultMetadata()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0xE1);

        DatabaseEncryptionOptions opts = new()
        {
            CipherSuite = CipherSuiteType.Salsa20Poly1305,
            PageSize = 16384
        };

        using (CipherStorageDevice cipher = new(inner, key, opts))
        {
            Assert.Equal(CipherSuiteType.Salsa20Poly1305, cipher.CipherSuite);
            Assert.Equal(16384, cipher.PageSize);

            using IStorageFile file = cipher.OpenFile("salsa.dat", writable: true, truncate: true);
            byte[] payload = new byte[20000];
            Array.Fill(payload, (byte)0x5A);
            file.WriteAt(0L, payload);
        }

        // Reopen with default options — vault metadata must take precedence
        using CipherStorageDevice reopened = new(inner, key);
        Assert.Equal(CipherSuiteType.Salsa20Poly1305, reopened.CipherSuite);
        Assert.Equal(16384, reopened.PageSize);

        using IStorageFile readBack = reopened.OpenFile("salsa.dat", writable: false);
        byte[] actual = new byte[20000];
        Assert.Equal(20000, readBack.ReadAt(0L, actual));
        Assert.All(actual, static b => Assert.Equal((byte)0x5A, b));
    }

    [Fact]
    public void UseEncryption_WithInvalidConfigurationAndReservedVaultAccess_ThrowsExpectedExceptions()
    {
        Bytes32 zeroKey = default;
        DatabaseEncryptionException zeroEx = Assert.Throws<DatabaseEncryptionException>(() =>
            _ = new DatabaseDataSourceBuilder().UseEncryption(zeroKey));
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidConfiguration, zeroEx.ErrorCode);

        Bytes32 validKey = CreateKey(0xF1);
        DatabaseEncryptionException suiteEx = Assert.Throws<DatabaseEncryptionException>(() =>
            _ = new DatabaseDataSourceBuilder()
                .UseEncryption(validKey, static opts => opts.CipherSuite = CipherSuiteType.Chacha20)
                .Build());
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidConfiguration, suiteEx.ErrorCode);

        DatabaseEncryptionException pageEx = Assert.Throws<DatabaseEncryptionException>(() =>
            _ = new DatabaseDataSourceBuilder()
                .UseEncryption(validKey, static opts => opts.PageSize = 5000)
                .Build());
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidConfiguration, pageEx.ErrorCode);

        using InMemoryStorageDevice inner = new();
        using CipherStorageDevice cipher = new(inner, validKey);

        _ = Assert.Throws<UnauthorizedAccessException>(() => cipher.OpenFile(DatabaseVaultFile.VaultFileName, writable: false));
        _ = Assert.Throws<UnauthorizedAccessException>(() => cipher.DeleteFile(DatabaseVaultFile.VaultFileName));
        _ = Assert.Throws<UnauthorizedAccessException>(() => cipher.MoveFile("a.dat", DatabaseVaultFile.VaultFileName, overwrite: true));
    }

    [Fact]
    public void DatabaseEncryption_VerifyKeyIsEncryptedAndOfflineRotate_BehaveAsExpected()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_enc_util_{Guid.NewGuid():N}");
        try
        {
            Assert.False(DatabaseEncryption.IsEncryptedDirectory(tempDir));

            Bytes32 key1 = CreateKey(0x19);
            Bytes32 key2 = CreateKey(0x2A);

            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key1)
                .RegisterTable<AllTypesRow>()
                .Build())
            {
                _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new AllTypesRow { Id = 5UL, Int32Val = 55 }));
            }

            Assert.True(DatabaseEncryption.IsEncryptedDirectory(tempDir));
            Assert.True(DatabaseEncryption.VerifyKey(tempDir, key1));
            Assert.False(DatabaseEncryption.VerifyKey(tempDir, key2));

            DatabaseEncryption.RotateMasterKey(tempDir, key1, key2);

            Assert.False(DatabaseEncryption.VerifyKey(tempDir, key1));
            Assert.True(DatabaseEncryption.VerifyKey(tempDir, key2));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Build_OnRealDiskWithWalRollbackSnapshotTieredAndFileStore_RecoversCompleteState()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_enc_e2e_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key = CreateKey(0x7F);
            BlobId blobId;

            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key.AsSpan())
                .Configure(static opts =>
                {
                    opts.CheckpointOnDispose = true;
                    opts.SyncMode = WalSyncMode.FlushPerCommit;
                    opts.PageSlotCapacity = 64;
                    opts.TieredMemoryBudgetBytes = 4096L;
                })
                .RegisterTable<AllTypesRow>()
                .RegisterTable<RegTieredLogRow>()
                .Build())
            {
                blobId = db.Files.Put("EncryptedDiskBlob"u8, "enc.bin", compress: true);

                _ = db.ExecuteTransaction(blobId, static (tx, bid) =>
                {
                    _ = tx.Insert(new AllTypesRow { Id = 1UL, Int32Val = 777, BlobVal = bid, StringVal = "CommittedRow" });
                });

                _ = Assert.Throws<InvalidOperationException>(() =>
                    db.ExecuteTransaction(static tx =>
                    {
                        _ = tx.Insert(new AllTypesRow { Id = 2UL, Int32Val = 888, StringVal = "RolledBackRow" });
                        throw new InvalidOperationException("Simulated rollback");
                    }));
            }

            using DatabaseDataSource recovered = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key)
                .RegisterTable<AllTypesRow>()
                .RegisterTable<RegTieredLogRow>()
                .Build();

            Assert.True(recovered.IsEncrypted);
            recovered.Read(static snap =>
            {
                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(1UL, out AllTypesRow r1));
                Assert.Equal(777, r1.Int32Val);
                Assert.Equal("CommittedRow", r1.StringVal);
                Assert.False(snap.TryFindByKey<ulong, AllTypesRow>(2UL, out _));
            });

            using BufferLease lease = recovered.Files.ReadLease(blobId);
            Assert.Equal("EncryptedDiskBlob"u8.ToArray(), lease.Span.ToArray());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void WriteAt_RandomizedDifferentialFuzzAgainstMemoryBuffer_MatchesByteForByte()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x23);
        using CipherStorageDevice cipher = new(inner, key);

        Random rng = new(1337);
        List<byte> reference = [];
        IStorageFile file = cipher.OpenFile("fuzz.dat", writable: true, truncate: true);
        try
        {
            for (int step = 0; step < 500; step++)
            {
                int op = rng.Next(100);
                if (op < 55)
                {
                    // WriteAt at arbitrary offset (including sparse offsets beyond EOF)
                    int maxOffset = Math.Max(16384, reference.Count + 6000);
                    int offset = rng.Next(maxOffset);
                    int len = rng.Next(0, 5000);
                    byte[] data = new byte[len];
                    rng.NextBytes(data);

                    file.WriteAt(offset, data);
                    int requiredLen = Math.Max(reference.Count, offset + len);
                    while (reference.Count < requiredLen)
                    {
                        reference.Add(0);
                    }

                    for (int i = 0; i < len; i++)
                    {
                        reference[offset + i] = data[i];
                    }
                }
                else if (op < 75)
                {
                    // SetLength (shrink or grow)
                    int newLen = rng.Next(0, 20000);
                    file.SetLength(newLen);
                    if (newLen < reference.Count)
                    {
                        reference.RemoveRange(newLen, reference.Count - newLen);
                    }
                    else
                    {
                        while (reference.Count < newLen)
                        {
                            reference.Add(0);
                        }
                    }
                }
                else if (op < 92)
                {
                    // ReadAt random slice
                    Assert.Equal(reference.Count, file.Length);
                    if (reference.Count > 0)
                    {
                        int offset = rng.Next(reference.Count + 128);
                        int len = rng.Next(0, 6000);
                        byte[] actual = new byte[len];
                        int read = file.ReadAt(offset, actual);
                        int expectedRead = offset >= reference.Count ? 0 : Math.Min(len, reference.Count - offset);
                        Assert.Equal(expectedRead, read);
                        for (int i = 0; i < expectedRead; i++)
                        {
                            Assert.Equal(reference[offset + i], actual[i]);
                        }
                    }
                }
                else
                {
                    // Close and reopen to verify persistence & header sync
                    file.Flush(flushToDisk: true);
                    file.Dispose();
                    file = cipher.OpenFile("fuzz.dat", writable: true, truncate: false);
                }
            }

            Assert.Equal(reference.Count, file.Length);
            byte[] fullActual = new byte[reference.Count];
            int totalRead = file.ReadAt(0L, fullActual);
            Assert.Equal(reference.Count, totalRead);
            Assert.Equal(reference.ToArray(), fullActual);
        }
        finally
        {
            file.Dispose();
        }
    }

    [Fact]
    public void WriteAt_RewritingSamePlaintextAtSameOffset_ProducesDistinctCiphertexts()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x34);
        using CipherStorageDevice cipher = new(inner, key);

        int physicalPageSize = DatabaseEncryptionOptions.DefaultPageSize +
                               EncryptionKeyGuards.GetEnvelopeOverhead(CipherSuiteType.Chacha20Poly1305);
        byte[] plaintext = Encoding.UTF8.GetBytes("Identical-WAL-Frame-Rewritten-At-Offset-Zero");

        using (IStorageFile file = cipher.OpenFile("nonce.dat", writable: true, truncate: true))
        {
            file.WriteAt(0L, plaintext);
        }

        byte[] firstCipherPage = new byte[physicalPageSize];
        using (IStorageFile raw1 = inner.OpenFile("nonce.dat", writable: false))
        {
            Assert.Equal(physicalPageSize, raw1.ReadAt(EncryptedFileHeader.FileHeaderSize, firstCipherPage));
        }

        using (IStorageFile file = cipher.OpenFile("nonce.dat", writable: true, truncate: false))
        {
            file.WriteAt(0L, plaintext);
        }

        byte[] secondCipherPage = new byte[physicalPageSize];
        using (IStorageFile raw2 = inner.OpenFile("nonce.dat", writable: false))
        {
            Assert.Equal(physicalPageSize, raw2.ReadAt(EncryptedFileHeader.FileHeaderSize, secondCipherPage));
        }

        Assert.NotEqual(firstCipherPage, secondCipherPage);
    }

    [Fact]
    public void ReadAt_WhenPageTransplantedFromAnotherFile_ThrowsAuthenticationFailed()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x45);
        using CipherStorageDevice cipher = new(inner, key);

        int physicalPageSize = DatabaseEncryptionOptions.DefaultPageSize +
                               EncryptionKeyGuards.GetEnvelopeOverhead(CipherSuiteType.Chacha20Poly1305);

        using (IStorageFile a = cipher.OpenFile("fileA.dat", writable: true, truncate: true))
        {
            a.WriteAt(0L, "Payload-From-File-A"u8);
        }

        using (IStorageFile b = cipher.OpenFile("fileB.dat", writable: true, truncate: true))
        {
            b.WriteAt(0L, "Payload-From-File-B"u8);
        }

        byte[] pageFromA = new byte[physicalPageSize];
        using (IStorageFile rawA = inner.OpenFile("fileA.dat", writable: false))
        {
            Assert.Equal(physicalPageSize, rawA.ReadAt(EncryptedFileHeader.FileHeaderSize, pageFromA));
        }

        using (IStorageFile rawB = inner.OpenFile("fileB.dat", writable: true))
        {
            rawB.WriteAt(EncryptedFileHeader.FileHeaderSize, pageFromA);
        }

        using IStorageFile readB = cipher.OpenFile("fileB.dat", writable: false);
        byte[] dst = new byte[19];
        DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() => _ = readB.ReadAt(0L, dst));
        Assert.Equal(DatabaseEncryptionErrorCode.AuthenticationFailed, ex.ErrorCode);
    }

    [Fact]
    public void VaultAndHeaderCorruption_AcrossAllMalformedCases_ThrowsExpectedErrorCodes()
    {
        Bytes32 key = CreateKey(0x56);

        // 1. Truncated db.vault
        using (InMemoryStorageDevice inner = new())
        {
            using (CipherStorageDevice _ = new(inner, key))
            {
            }

            inner.DeleteFile(DatabaseVaultFile.VaultBackupFileName);
            using (IStorageFile vault = inner.OpenFile(DatabaseVaultFile.VaultFileName, writable: true))
            {
                vault.SetLength(10L);
            }

            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using CipherStorageDevice _ = new(inner, key);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedVault, ex.ErrorCode);
        }

        // 2. Bad magic in db.vault
        using (InMemoryStorageDevice inner = new())
        {
            using (CipherStorageDevice _ = new(inner, key))
            {
            }

            inner.DeleteFile(DatabaseVaultFile.VaultBackupFileName);
            inner.CorruptFileByte(DatabaseVaultFile.VaultFileName, 0L, 0xFF);
            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using CipherStorageDevice _ = new(inner, key);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedVault, ex.ErrorCode);
        }

        // 3. Unsupported version in db.vault
        using (InMemoryStorageDevice inner = new())
        {
            using (CipherStorageDevice _ = new(inner, key))
            {
            }

            inner.DeleteFile(DatabaseVaultFile.VaultBackupFileName);
            using (IStorageFile vault = inner.OpenFile(DatabaseVaultFile.VaultFileName, writable: true))
            {
                vault.WriteAt(4L, [99]);
            }

            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using CipherStorageDevice _ = new(inner, key);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.UnsupportedFormatVersion, ex.ErrorCode);
        }

        // 4. Invalid cipher suite in db.vault
        using (InMemoryStorageDevice inner = new())
        {
            using (CipherStorageDevice _ = new(inner, key))
            {
            }

            inner.DeleteFile(DatabaseVaultFile.VaultBackupFileName);
            using (IStorageFile vault = inner.OpenFile(DatabaseVaultFile.VaultFileName, writable: true))
            {
                vault.WriteAt(5L, [0]);
            }

            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using CipherStorageDevice _ = new(inner, key);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedVault, ex.ErrorCode);
        }

        // 5. Invalid page size in db.vault
        using (InMemoryStorageDevice inner = new())
        {
            using (CipherStorageDevice _ = new(inner, key))
            {
            }

            inner.DeleteFile(DatabaseVaultFile.VaultBackupFileName);
            using (IStorageFile vault = inner.OpenFile(DatabaseVaultFile.VaultFileName, writable: true))
            {
                vault.WriteAt(8L, [0x01, 0x00, 0x00, 0x00]);
            }

            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using CipherStorageDevice _ = new(inner, key);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedVault, ex.ErrorCode);
        }

        // 6. Encrypted file exists without db.vault
        using (InMemoryStorageDevice inner = new())
        {
            using (CipherStorageDevice cipher = new(inner, key))
            {
                using IStorageFile f = cipher.OpenFile("orphan.dat", writable: true, truncate: true);
                f.WriteAt(0L, "OrphanData"u8);
            }

            inner.DeleteFile(DatabaseVaultFile.VaultFileName);
            inner.DeleteFile(DatabaseVaultFile.VaultBackupFileName);
            DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() =>
            {
                using CipherStorageDevice _ = new(inner, key);
            });
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedVault, ex.ErrorCode);
        }

        // 7. Encrypted file header corruption: truncated, bad magic, unsupported version
        using (InMemoryStorageDevice inner = new())
        {
            using (CipherStorageDevice cipher = new(inner, key))
            {
                using (IStorageFile f = cipher.OpenFile("trunc.dat", writable: true, truncate: true))
                {
                    f.WriteAt(0L, "abc"u8);
                }

                using (IStorageFile f = cipher.OpenFile("badmagic.dat", writable: true, truncate: true))
                {
                    f.WriteAt(0L, "abc"u8);
                }

                using (IStorageFile f = cipher.OpenFile("badver.dat", writable: true, truncate: true))
                {
                    f.WriteAt(0L, "abc"u8);
                }

                using (IStorageFile f = cipher.OpenFile("newver.dat", writable: true, truncate: true))
                {
                    f.WriteAt(0L, "abc"u8);
                }
            }

            using (IStorageFile rawTrunc = inner.OpenFile("trunc.dat", writable: true))
            {
                rawTrunc.SetLength(50L);
            }

            inner.CorruptFileByte("badmagic.dat", 1L, 0xFF);
            using (IStorageFile rawVer = inner.OpenFile("badver.dat", writable: true))
            {
                rawVer.WriteAt(4L, [99]);
            }

            using (IStorageFile rawNew = inner.OpenFile("newver.dat", writable: true))
            {
                // Another version with a header that does not authenticate as the supported one.
                rawNew.WriteAt(4L, [99]);
                rawNew.WriteAt(12L, [1, 2, 3, 4]);
            }

            using CipherStorageDevice reopened = new(inner, key);
            DatabaseEncryptionException truncEx = Assert.Throws<DatabaseEncryptionException>(() =>
                _ = reopened.OpenFile("trunc.dat", writable: false));
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedFileHeader, truncEx.ErrorCode);

            DatabaseEncryptionException magicEx = Assert.Throws<DatabaseEncryptionException>(() =>
                _ = reopened.OpenFile("badmagic.dat", writable: false));
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedFileHeader, magicEx.ErrorCode);

            DatabaseEncryptionException verEx = Assert.Throws<DatabaseEncryptionException>(() =>
                _ = reopened.OpenFile("badver.dat", writable: false));
            Assert.Equal(DatabaseEncryptionErrorCode.CorruptedFileHeader, verEx.ErrorCode);

            DatabaseEncryptionException newEx = Assert.Throws<DatabaseEncryptionException>(() =>
                _ = reopened.OpenFile("newver.dat", writable: false));
            Assert.Equal(DatabaseEncryptionErrorCode.UnsupportedFormatVersion, newEx.ErrorCode);
        }
    }

    [Theory]
    [InlineData("db.vault")]
    [InlineData("DB.VAULT")]
    [InlineData("./db.vault")]
    [InlineData(".\\db.vault")]
    [InlineData("sub/../db.vault")]
    [InlineData("db.vault.tmp")]
    [InlineData("db.vault.bak")]
    [InlineData("wal.seg.encmig.tmp")]
    public void ReservedVaultPaths_WithTraversalAndCaseVariants_ThrowUnauthorizedAccessException(string candidatePath)
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x67);
        using CipherStorageDevice cipher = new(inner, key);

        Assert.False(cipher.FileExists(candidatePath));
        _ = Assert.Throws<UnauthorizedAccessException>(() => _ = cipher.OpenFile(candidatePath, writable: false));
        _ = Assert.Throws<UnauthorizedAccessException>(() => cipher.DeleteFile(candidatePath));
        _ = Assert.Throws<UnauthorizedAccessException>(() => cipher.MoveFile("normal.dat", candidatePath, overwrite: true));
    }

    [Fact]
    public void WriteAt_WhenInnerDeviceSimulatesTornWriteOrFlushFailure_ThrowsIOExceptionAndPreservesLogicalLength()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x78);
        using CipherStorageDevice cipher = new(inner, key);

        using IStorageFile file = cipher.OpenFile("fault.dat", writable: true, truncate: true);
        file.WriteAt(0L, "CommittedPrefix"u8);
        Assert.Equal(15L, file.Length);

        inner.ArmTornWrite(50);
        _ = Assert.Throws<IOException>(() => file.WriteAt(15L, "UncommittedSuffix"u8));
        Assert.Equal(15L, file.Length);

        inner.ArmFlushFailure();
        _ = Assert.Throws<IOException>(() => file.Flush(flushToDisk: true));
    }

    [Fact]
    public async Task ConcurrentReadsWritesSnapshotsAndKeyRotation_OnEncryptedDataSource_MaintainsConsistency()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_enc_conc_{Guid.NewGuid():N}");
        try
        {
            Bytes32 key1 = CreateKey(0x89);
            Bytes32 key2 = CreateKey(0x9A);
            Bytes32 key3 = CreateKey(0xAB);

            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key1)
                .Configure(static opts => opts.SyncMode = WalSyncMode.FlushPerCommit)
                .RegisterTable<AllTypesRow>()
                .Build())
            {
                Assert.True(db.IsEncrypted);
                Assert.Contains("encrypted=True", db.GenerateReport(), StringComparison.Ordinal);

                const int totalWrites = 40;
                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
                Task writerTask = Task.Run(() =>
                {
                    for (int i = 1; i <= totalWrites; i++)
                    {
                        _ = db.ExecuteTransaction(i, static (tx, id) =>
                        {
                            _ = tx.Insert(new AllTypesRow
                            {
                                Id = (ulong)id,
                                Int32Val = id * 10,
                                StringVal = $"Row-{id}"
                            });
                        });

                        if (i == 15)
                        {
                            _ = db.CreateSnapshot(pruneWalSegments: false);
                            db.RotateEncryptionKey(key2, reencryptFiles: false);
                        }
                        else if (i == 30)
                        {
                            db.RotateEncryptionKey(key3, reencryptFiles: true);
                        }
                    }
                }, cts.Token);

                Task readerTask = Task.Run(() =>
                {
                    while (!writerTask.IsCompleted)
                    {
                        db.Read(static snap =>
                        {
                            _ = snap.Count<ulong, AllTypesRow>();
                        });
                    }
                }, cts.Token);

                await Task.WhenAll(writerTask, readerTask);
            }

            Assert.False(DatabaseEncryption.VerifyKey(tempDir, key1));
            Assert.False(DatabaseEncryption.VerifyKey(tempDir, key2));
            Assert.True(DatabaseEncryption.VerifyKey(tempDir, key3));

            using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .UseEncryption(key3)
                .RegisterTable<AllTypesRow>()
                .Build();

            reopened.Read(static snap =>
            {
                Assert.Equal(40, snap.Count<ulong, AllTypesRow>());
                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(40UL, out AllTypesRow last));
                Assert.Equal(400, last.Int32Val);
                Assert.Equal("Row-40", last.StringVal);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void UseStorageDevice_WithDirectCipherStorageDeviceAndDoubleEncryptionGuard_BehavesCorrectly()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key1 = CreateKey(0xBC);
        Bytes32 key2 = CreateKey(0xCD);
        using CipherStorageDevice cipher = new(inner, key1);

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(cipher)
            .RegisterTable<AllTypesRow>()
            .Build())
        {
            Assert.True(db.IsEncrypted);
            _ = db.ExecuteTransaction(static tx => _ = tx.Insert(new AllTypesRow { Id = 1UL, Int32Val = 42 }));
            db.RotateEncryptionKey(key2, reencryptFiles: false);
        }

        Assert.True(DatabaseEncryption.VerifyKey(inner, key2));

        DatabaseEncryptionException doubleEx = Assert.Throws<DatabaseEncryptionException>(() =>
        {
            using DatabaseDataSource _ = new DatabaseDataSourceBuilder()
                .UseStorageDevice(cipher)
                .UseEncryption(key2)
                .RegisterTable<AllTypesRow>()
                .Build();
        });
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidConfiguration, doubleEx.ErrorCode);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(8192)]
    [InlineData(16384)]
    [InlineData(32768)]
    [InlineData(65536)]
    public void PageSizes_AcrossAllSupportedPowersOfTwo_RoundTripCorrectly(int pageSize)
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0xDE);
        DatabaseEncryptionOptions opts = new()
        {
            PageSize = pageSize
        };

        int payloadLength = (pageSize * 2) + 123;
        byte[] expected = new byte[payloadLength];
        for (int i = 0; i < expected.Length; i++)
        {
            expected[i] = unchecked((byte)((i * 7) ^ (pageSize >> 8)));
        }

        using (CipherStorageDevice cipher = new(inner, key, opts))
        {
            Assert.Equal(pageSize, cipher.PageSize);
            using IStorageFile f = cipher.OpenFile("pagesize.dat", writable: true, truncate: true);
            f.WriteAt(0L, expected);
        }

        using CipherStorageDevice reopened = new(inner, key);
        Assert.Equal(pageSize, reopened.PageSize);
        using IStorageFile readBack = reopened.OpenFile("pagesize.dat", writable: false);
        byte[] actual = new byte[payloadLength];
        Assert.Equal(payloadLength, readBack.ReadAt(0L, actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void DatabaseEncryption_VerifyKeyOnCipherStorageDeviceInstance_ReturnsExpectedResult()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 validKey = CreateKey(0xEA);
        Bytes32 wrongKey = CreateKey(0xEB);
        using CipherStorageDevice cipher = new(inner, validKey);

        Assert.True(DatabaseEncryption.IsEncryptedStorage(cipher));
        Assert.True(DatabaseEncryption.VerifyKey(cipher, validKey));
        Assert.False(DatabaseEncryption.VerifyKey(cipher, wrongKey));
    }

    [Fact]
    public void WriteAt_WithOverflowingOffset_ThrowsOverflowException()
    {
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0xEC);
        using CipherStorageDevice cipher = new(inner, key);
        using IStorageFile file = cipher.OpenFile("overflow.dat", writable: true, truncate: true);

        _ = Assert.Throws<OverflowException>(() => file.WriteAt(long.MaxValue - 2L, "12345"u8));
        Assert.Equal(0L, file.Length);
    }

    [Fact]
    public void MigratePlaintextInPlace_WithEmptyZeroByteFile_MigratesAndReadsBackZeroLength()
    {
        using InMemoryStorageDevice inner = new();
        using (IStorageFile empty = inner.OpenFile("empty.dat", writable: true, truncate: true))
        {
            Assert.Equal(0L, empty.Length);
        }

        using (IStorageFile nonEmpty = inner.OpenFile("nonempty.dat", writable: true, truncate: true))
        {
            nonEmpty.WriteAt(0L, "HelloMigration"u8);
        }

        Bytes32 key = CreateKey(0xED);
        DatabaseEncryptionOptions opts = new()
        {
            PlaintextPolicy = DatabasePlaintextPolicy.EncryptInPlace
        };

        using (CipherStorageDevice cipher = new(inner, key, opts))
        {
            using (IStorageFile emptyRead = cipher.OpenFile("empty.dat", writable: false))
            {
                Assert.Equal(0L, emptyRead.Length);
            }

            using (IStorageFile nonEmptyRead = cipher.OpenFile("nonempty.dat", writable: false))
            {
                byte[] buf = new byte[14];
                Assert.Equal(14, nonEmptyRead.ReadAt(0L, buf));
                Assert.Equal("HelloMigration"u8.ToArray(), buf);
            }
        }

        using IStorageFile rawEmpty = inner.OpenFile("empty.dat", writable: false);
        Assert.Equal(EncryptedFileHeader.FileHeaderSize, rawEmpty.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpenFile_WalSegmentResetFromZeroFillOrTornHeader_SealsWithFreshKeysAndRoundTrips(bool tornHeader)
    {
        const string walName = "wal_00000000000000000001.seg";
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x6D);
        using (CipherStorageDevice vaultOnly = new(inner, key))
        {
        }

        using (IStorageFile seeded = inner.OpenFile(walName, writable: true, truncate: true))
        {
            byte[] leftover = tornHeader ? new byte[40] : new byte[4096];
            if (tornHeader)
            {
                "NLXA"u8.CopyTo(leftover);
            }

            seeded.WriteAt(0L, leftover);
            seeded.Flush(flushToDisk: true);
        }

        byte[] payload = Encoding.UTF8.GetBytes("RESET_SEGMENT_PAYLOAD_MUST_STAY_SECRET_0123456789");
        using (CipherStorageDevice cipher = new(inner, key))
        using (IStorageFile wal = cipher.OpenFile(walName, writable: true))
        {
            wal.SetLength(0L);
            Assert.Equal(0L, wal.Length);
            wal.WriteAt(0L, payload);
            wal.Flush(flushToDisk: true);
        }

        using (CipherStorageDevice reopenedCipher = new(inner, key))
        using (IStorageFile reopened = reopenedCipher.OpenFile(walName, writable: false))
        {
            Assert.Equal(payload.Length, reopened.Length);
            byte[] actual = new byte[payload.Length];
            Assert.Equal(payload.Length, reopened.ReadAt(0L, actual));
            Assert.Equal(payload, actual);
        }

        // The payload must not sit in clear on the backing device, and the header salt must be random.
        using IStorageFile raw = inner.OpenFile(walName, writable: false);
        byte[] rawBytes = new byte[raw.Length];
        _ = raw.ReadAt(0L, rawBytes);
        Assert.Equal(-1, rawBytes.AsSpan().IndexOf(payload));
        Assert.True(rawBytes.AsSpan(8, EncryptedFileHeader.FileSaltSize).IndexOfAnyExcept((byte)0) >= 0);
    }

    [Fact]
    public void ReadAt_WhenWalRecordIsDamaged_ThrowsOnlyForThatRecordAndKeepsTheFile()
    {
        const string walName = "wal_00000000000000000001.seg";
        using InMemoryStorageDevice inner = new();
        Bytes32 key = CreateKey(0x5C);
        long recordBStart;

        using (CipherStorageDevice cipher = new(inner, key))
        using (IStorageFile wal = cipher.OpenFile(walName, writable: true, truncate: true))
        {
            wal.WriteAt(0L, Enumerable.Repeat((byte)'A', 100).ToArray());
            using (IStorageFile raw = inner.OpenFile(walName, writable: false))
            {
                recordBStart = raw.Length;
            }

            wal.WriteAt(100L, Enumerable.Repeat((byte)'B', 100).ToArray());
            wal.WriteAt(200L, Enumerable.Repeat((byte)'C', 100).ToArray());
            wal.Flush(flushToDisk: true);
        }

        inner.CorruptFileByte(walName, recordBStart + 30L, 0xFF);

        using CipherStorageDevice reopenedCipher = new(inner, key);
        using IStorageFile reopened = reopenedCipher.OpenFile(walName, writable: true);
        byte[] part = new byte[100];

        Assert.Equal(300L, reopened.Length);
        Assert.Equal(100, reopened.ReadAt(0L, part));
        Assert.All(part, static b => Assert.Equal((byte)'A', b));
        Assert.Equal(100, reopened.ReadAt(200L, part));
        Assert.All(part, static b => Assert.Equal((byte)'C', b));
        DatabaseEncryptionException ex = Assert.Throws<DatabaseEncryptionException>(() => reopened.ReadAt(100L, part));
        Assert.Equal(DatabaseEncryptionErrorCode.AuthenticationFailed, ex.ErrorCode);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(96L)]
    public void OpenFile_WhenOneCopyOfTheWalHeaderIsDamaged_ReadsThroughTheOtherCopy(long copyOffset)
    {
        const string walName = "wal_00000000000000000001.seg";
        for (long position = 0L; position < 28L; position++)
        {
            using InMemoryStorageDevice inner = new();
            Bytes32 key = CreateKey(0x5D);
            using (CipherStorageDevice cipher = new(inner, key))
            using (IStorageFile wal = cipher.OpenFile(walName, writable: true, truncate: true))
            {
                wal.WriteAt(0L, "payload"u8);
            }

            inner.CorruptFileByte(walName, copyOffset + position, 0x01);

            using CipherStorageDevice reopenedCipher = new(inner, key);
            using IStorageFile reopened = reopenedCipher.OpenFile(walName, writable: false);
            byte[] actual = new byte[7];
            Assert.Equal(7, reopened.ReadAt(0L, actual));
            Assert.Equal("payload"u8.ToArray(), actual);
        }
    }
}
