// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Primitives;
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
}
