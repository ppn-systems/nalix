// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using System.Text.Json;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests;

public sealed class DatabaseDataSourceTests
{
    [Fact]
    public void CreateSnapshot_WithBytes32IndexedColumns_RecoversStateWithoutAffectingBlobGc()
    {
        using InMemoryStorageDevice device = new();

        byte[] hashBytes1 = new byte[Bytes32.Size];
        byte[] hashBytes2 = new byte[Bytes32.Size];
        for (int i = 0; i < Bytes32.Size; i++)
        {
            hashBytes1[i] = (byte)(i + 10);
            hashBytes2[i] = (byte)(250 - i);
        }

        Bytes32 hash1 = new(hashBytes1);
        Bytes32 hash2 = new(hashBytes2);
        BlobId policyBlobId;

        using (TieredAndFilesDbContext db = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device)))
        {
            policyBlobId = db.Files.Put("policy-v1"u8, "policy.json", compress: false);

            _ = db.Tokens.Add(new ApiTokenRow
            {
                SecretHash = hash1,
                SecondaryHash = hash2,
                PolicyBlob = policyBlobId
            });

            _ = db.CreateSnapshot(pruneWalSegments: true);

            _ = db.Tokens.Add(new ApiTokenRow
            {
                SecretHash = hash2,
                SecondaryHash = null,
                PolicyBlob = BlobId.Empty
            });

            _ = db.Files.Put("unused-blob"u8, "unused.bin", compress: false);
            int reclaimed = db.Files.ReclaimOrphanedFiles();
            Assert.Equal(1, reclaimed);
            Assert.True(db.Files.Exists(policyBlobId));
        }

        using (TieredAndFilesDbContext reopened = TieredAndFilesDbContext.Create(b => _ = b.UseStorageDevice(device)))
        {
            Assert.Equal(2, reopened.Tokens.Count);
            Assert.True(reopened.Tokens.TryFindByIndex(ApiTokenRow.IndexBySecretHash, hash1, out ApiTokenRow row1));
            Assert.Equal(hash1, row1.SecretHash);
            Assert.Equal(hash2, row1.SecondaryHash);
            Assert.Equal(policyBlobId, row1.PolicyBlob);

            Assert.True(reopened.Tokens.TryFindByIndex(ApiTokenRow.IndexBySecretHash, hash2, out ApiTokenRow row2));
            Assert.Equal(hash2, row2.SecretHash);
            Assert.Null(row2.SecondaryHash);
            Assert.True(row2.PolicyBlob.IsEmpty);
        }
    }

    [Fact]
    public void WriteReportData_BeforeAndAfterDispose_ProducesValidJsonAndThrowsObjectDisposed()
    {
        DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<ulong, ArenaPlayer>()
            .Build();

        using (MemoryStream stream = new())
        {
            using (Utf8JsonWriter writer = new(stream))
            {
                db.WriteReportData(writer);
            }

            string json = Encoding.UTF8.GetString(stream.ToArray());
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Equal(4, doc.RootElement.GetProperty("tableCount").GetInt32());
            Assert.Equal(0L, doc.RootElement.GetProperty("totalRows").GetInt64());
        }

        db.Dispose();
        _ = Assert.Throws<ObjectDisposedException>(() => _ = db.GenerateReport());
        _ = Assert.Throws<ObjectDisposedException>(() =>
        {
            using MemoryStream ms = new();
            using Utf8JsonWriter w = new(ms);
            db.WriteReportData(w);
        });
    }

    [Fact]
    public void ExecuteTransaction_WithAllSupportedColumnTypesAndNulls_RoundTripsWalAndSnapshot()
    {
        using InMemoryStorageDevice device = new();
        Guid guid = Guid.NewGuid();
        byte[] raw32 = new byte[Bytes32.Size];
        Array.Fill(raw32, (byte)0x3C);
        Bytes32 b32 = new(raw32);

        using (DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(static opts => opts.CompressSnapshots = true)
            .RegisterTable<AllTypesRow>()
            .Build())
        {
            _ = db.ExecuteTransaction((guid, b32), static (tx, s) =>
            {
                _ = tx.Insert(new AllTypesRow
                {
                    Id = 1UL,
                    BoolVal = true,
                    NullableBoolVal = true,
                    ByteVal = byte.MaxValue,
                    NullableByteVal = byte.MinValue,
                    SByteVal = sbyte.MinValue,
                    NullableSByteVal = sbyte.MaxValue,
                    Int16Val = short.MinValue,
                    NullableInt16Val = short.MaxValue,
                    UInt16Val = ushort.MaxValue,
                    NullableUInt16Val = ushort.MinValue,
                    Int32Val = int.MinValue,
                    NullableInt32Val = int.MaxValue,
                    UInt32Val = uint.MaxValue,
                    NullableUInt32Val = 12U,
                    Int64Val = long.MinValue,
                    NullableInt64Val = long.MaxValue,
                    NullableUInt64Val = ulong.MaxValue,
                    SingleVal = -12.5F,
                    NullableSingleVal = 6.25F,
                    DoubleVal = Math.PI,
                    NullableDoubleVal = -Math.E,
                    DecimalVal = 987654321.123456M,
                    NullableDecimalVal = -0.0001M,
                    GuidVal = s.guid,
                    NullableGuidVal = s.guid,
                    StringVal = "full-row",
                    BinaryVal = [7, 8, 9],
                    ReadOnlyBinaryVal = new byte[] { 10, 11 },
                    BlobVal = new BlobId(s.b32),
                    NullableBlobVal = new BlobId(s.b32),
                    Bytes32Val = s.b32,
                    NullableBytes32Val = s.b32
                });

                _ = tx.Insert(new AllTypesRow
                {
                    Id = 2UL,
                    StringVal = string.Empty,
                    BinaryVal = null!,
                    ReadOnlyBinaryVal = ReadOnlyMemory<byte>.Empty
                });
            });

            _ = db.CreateSnapshot(pruneWalSegments: true);
        }

        using (DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .RegisterTable<AllTypesRow>()
            .Build())
        {
            _ = reopened.Read((guid, b32), static (snap, s) =>
            {
                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(1UL, out AllTypesRow r1));
                Assert.Equal(decimal.Round(987654321.123456M, 6), r1.DecimalVal);
                Assert.Equal(s.guid, r1.GuidVal);
                Assert.Equal("full-row", r1.StringVal);
                Assert.Equal(new byte[] { 7, 8, 9 }, r1.BinaryVal);
                Assert.Equal(new byte[] { 10, 11 }, r1.ReadOnlyBinaryVal.ToArray());
                Assert.Equal(new BlobId(s.b32), r1.BlobVal);
                Assert.Equal(s.b32, r1.Bytes32Val);

                Assert.True(snap.TryFindByKey<ulong, AllTypesRow>(2UL, out AllTypesRow r2));
                Assert.Null(r2.NullableBoolVal);
                Assert.Null(r2.NullableDecimalVal);
                Assert.Null(r2.NullableGuidVal);
                Assert.Null(r2.NullableBlobVal);
                Assert.Null(r2.NullableBytes32Val);
                Assert.Equal(string.Empty, r2.StringVal);
                Assert.Null(r2.BinaryVal);
                Assert.True(r2.ReadOnlyBinaryVal.IsEmpty);
                return 0;
            });
        }
    }

    [Fact]
    public void Dispose_WhenCheckpointThrowsNonIoException_ReleasesDirectoryForReopen()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_dispose_ckpt_{Guid.NewGuid():N}");
        Span<byte> raw = stackalloc byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(i + 7);
        }

        Bytes32 key = new(raw);
        try
        {
            FileSystemStorageDevice inner = new(dir);
            CipherStorageDevice device = new(inner, key);
            DatabaseDataSource db = new DatabaseDataSourceBuilder()
                .UseStorageDevice(device)
                .RegisterTable<uint, HardeningFaction>()
                .Build();
            _ = db.ExecuteTransaction(static tx => tx.Insert(new HardeningFaction { Id = 1U, Name = "kept" }));

            // The caller-owned device going away first makes the checkpoint-on-dispose throw ObjectDisposedException.
            device.Dispose();
            Exception? disposeError = Record.Exception(db.Dispose);
            Assert.NotNull(disposeError);
            Assert.IsNotType<IOException>(disposeError, exactMatch: false);

            using DatabaseDataSource reopened = new DatabaseDataSourceBuilder()
                .UseDirectory(dir)
                .UseEncryption(key)
                .RegisterTable<uint, HardeningFaction>()
                .Build();
            Assert.True(reopened.Read(static snap => snap.TryFindByKey<uint, HardeningFaction>(1U, out _)));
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
