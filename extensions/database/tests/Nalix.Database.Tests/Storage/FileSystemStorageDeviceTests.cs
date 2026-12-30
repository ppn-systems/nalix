// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests.Storage;

public sealed class FileSystemStorageDeviceTests
{
    [Theory]
    [InlineData("../escape.dat")]
    [InlineData("sub/../../escape.dat")]
    public void OpenFile_WhenPathEscapesRootDirectory_ThrowsUnauthorizedAccessException(string relativePath)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_fs_{Guid.NewGuid():N}");
        try
        {
            using FileSystemStorageDevice device = new(tempDir);
            _ = Assert.Throws<UnauthorizedAccessException>(() =>
            {
                using IStorageFile _ = device.OpenFile(relativePath, writable: true);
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
    public void WriteAt_WithMoveTruncateFlushAndDeleteOnDisk_PersistsExactFileState()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_fs_{Guid.NewGuid():N}");
        try
        {
            using FileSystemStorageDevice device = new(tempDir);

            using (IStorageFile file = device.OpenFile("temp.bin", writable: true, truncate: true))
            {
                file.WriteAt(0L, "HelloWorld"u8);
                file.Flush(flushToDisk: true);
                Assert.Equal(10L, file.Length);

                file.SetLength(5L);
                Assert.Equal(5L, file.Length);
            }

            device.MoveFile("temp.bin", "final.bin", overwrite: true);
            Assert.False(device.FileExists("temp.bin"));
            Assert.True(device.FileExists("final.bin"));

            using (IStorageFile reopened = device.OpenFile("final.bin", writable: false))
            {
                byte[] buf = new byte[5];
                int read = reopened.ReadAt(0L, buf);
                Assert.Equal(5, read);
                Assert.Equal("Hello"u8.ToArray(), buf);
            }

            Assert.Contains("final.bin", device.ListFiles());
            device.DeleteFile("final.bin");
            Assert.False(device.FileExists("final.bin"));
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
    public void Build_WithRealDiskDirectoryCheckpointOnDisposeAndAllTypes_RecoversCompleteState()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"nalix_db_e2e_{Guid.NewGuid():N}");
        try
        {
            byte[] b32Raw = new byte[Bytes32.Size];
            Array.Fill(b32Raw, (byte)0x5C);
            Bytes32 b32 = new(b32Raw);
            Guid guid = Guid.NewGuid();
            BlobId blobId;

            using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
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
                blobId = db.Files.Put("disk-blob-payload"u8, "disk.bin", compress: false);

                _ = db.ExecuteTransaction((guid, b32, blobId), static (tx, s) =>
                {
                    _ = tx.Insert(new AllTypesRow
                    {
                        Id = 1UL,
                        BoolVal = true,
                        NullableBoolVal = false,
                        ByteVal = 250,
                        NullableByteVal = 12,
                        SByteVal = -120,
                        NullableSByteVal = null,
                        Int16Val = -30_000,
                        NullableInt16Val = 123,
                        UInt16Val = 65_000,
                        NullableUInt16Val = null,
                        Int32Val = -123_456,
                        NullableInt32Val = 789,
                        UInt32Val = 4_000_000_000U,
                        NullableUInt32Val = null,
                        Int64Val = -9_000_000_000L,
                        NullableInt64Val = 42L,
                        NullableUInt64Val = 99UL,
                        SingleVal = 3.25F,
                        NullableSingleVal = null,
                        DoubleVal = 9.75D,
                        NullableDoubleVal = -1.5D,
                        DecimalVal = 12345.6789M,
                        NullableDecimalVal = null,
                        GuidVal = s.guid,
                        NullableGuidVal = s.guid,
                        StringVal = "disk-row",
                        BinaryVal = [1, 2, 3],
                        ReadOnlyBinaryVal = new byte[] { 4, 5 },
                        BlobVal = s.blobId,
                        NullableBlobVal = null,
                        Bytes32Val = s.b32,
                        NullableBytes32Val = s.b32
                    });

                    for (int i = 1; i <= 300; i++)
                    {
                        _ = tx.Insert(new RegTieredLogRow { Payload = $"disk_tiered_{i}" });
                    }
                });
            }

            using (DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .UseDirectory(tempDir)
                .RegisterTable<AllTypesRow>()
                .RegisterTable<RegTieredLogRow>()
                .Build())
            {
                _ = reopened.Read((guid, b32, blobId), static (snap, s) =>
                {
                    Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(1UL, out AllTypesRow row));
                    Assert.True(row.BoolVal);
                    Assert.Equal(false, row.NullableBoolVal);
                    Assert.Equal((byte)250, row.ByteVal);
                    Assert.Equal((sbyte)-120, row.SByteVal);
                    Assert.Null(row.NullableSByteVal);
                    Assert.Equal(12345.6789M, row.DecimalVal);
                    Assert.Equal(s.guid, row.GuidVal);
                    Assert.Equal("disk-row", row.StringVal);
                    Assert.Equal(new byte[] { 1, 2, 3 }, row.BinaryVal);
                    Assert.Equal(new byte[] { 4, 5 }, row.ReadOnlyBinaryVal.ToArray());
                    Assert.Equal(s.blobId, row.BlobVal);
                    Assert.Null(row.NullableBlobVal);
                    Assert.Equal(s.b32, row.Bytes32Val);
                    Assert.Equal(s.b32, row.NullableBytes32Val);
                    Assert.Equal(300, snap.Count<RegTieredLogRow>());
                    return 0;
                });

                using BufferLease lease = reopened.Files.ReadLease(blobId);
                Assert.Equal("disk-blob-payload"u8.ToArray(), lease.Span.ToArray());
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
