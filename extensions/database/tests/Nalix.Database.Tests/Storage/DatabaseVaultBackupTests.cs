// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Security;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Storage;

public sealed class DatabaseVaultBackupTests
{
    private const string Vault = DatabaseVaultFile.VaultFileName;
    private const string Backup = DatabaseVaultFile.VaultBackupFileName;

    private static readonly Bytes32 s_key = WalTestStore.CreateKey(0x42);
    private static readonly Bytes32 s_otherKey = WalTestStore.CreateKey(0x07);

    [Fact]
    public void Open_AnyVaultBitFlipped_OpensFromTheCopyAndRepairsTheVault()
    {
        using WalTestStore seed = CreateStore();
        byte[] intact = seed.Read(Vault);
        for (int offset = 0; offset < intact.Length; offset++)
        {
            using WalTestStore store = seed.Clone();
            store.FlipBit(Vault, offset);

            using (DatabaseRescueResult rescue = store.OpenRescue())
            {
                Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(rescue.DataSource));
            }

            Assert.NotEqual(intact, store.Read(Vault));
            using (DatabaseDataSource db = store.Open())
            {
                Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
            }

            Assert.Equal(intact, store.Read(Vault));
        }
    }

    [Theory]
    [InlineData(0, 512)]
    [InlineData(28, 512)]
    public void Open_VaultPartlyZeroed_OpensFromTheCopy(int start, int length)
    {
        using WalTestStore store = CreateStore();
        byte[] bytes = store.Read(Vault);
        bytes.AsSpan(start, Math.Min(length, bytes.Length - start)).Clear();
        store.Write(Vault, bytes);

        using DatabaseDataSource db = store.Open();
        Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
    }

    [Fact]
    public void Open_VaultMissing_OpensFromTheCopy()
    {
        using WalTestStore store = CreateStore();
        byte[] intact = store.Read(Vault);
        store.Delete(Vault);

        Assert.True(DatabaseEncryption.IsEncryptedStorage(store.Device));
        using (DatabaseDataSource db = store.Open())
        {
            Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
        }

        Assert.Equal(intact, store.Read(Vault));
    }

    [Fact]
    public void Open_VaultUnreadable_OpensFromTheCopy()
    {
        using WalTestStore store = CreateStore();
        store.Device.FailReads = static name => name == Vault;

        using DatabaseDataSource db = store.Open();
        Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
    }

    [Fact]
    public void Open_WrongKey_ReportsInvalidKeyForAnIntactOrDamagedVault()
    {
        using WalTestStore store = CreateStore();
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidKey, OpenFailure(store.Device, s_otherKey));
        Assert.False(DatabaseEncryption.VerifyKey(store.Device, s_otherKey));

        store.FlipBit(Vault, 20L);
        byte[] damaged = store.Read(Vault);
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidKey, OpenFailure(store.Device, s_otherKey));
        Assert.Equal(damaged, store.Read(Vault));
        Assert.True(DatabaseEncryption.VerifyKey(store.Device, s_key));
        Assert.Equal(damaged, store.Read(Vault));
    }

    [Fact]
    public void Open_CopyMissingOrDamaged_WritesItAgain()
    {
        using WalTestStore store = CreateStore();
        byte[] intact = store.Read(Backup);

        store.Delete(Backup);
        store.Open().Dispose();
        Assert.Equal(intact, store.Read(Backup));

        store.FlipBit(Backup, 40L);
        store.Open().Dispose();
        Assert.Equal(intact, store.Read(Backup));
    }

    [Fact]
    public void Open_CopyCannotBeWritten_StillOpens()
    {
        using WalTestStore store = CreateStore();
        store.Delete(Backup);
        store.Device.FailMoves = true;

        using DatabaseDataSource db = store.Open();
        Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RotateMasterKey_Completed_LeavesNoCopyForTheOldKey(bool reencryptFiles)
    {
        using WalTestStore store = CreateStore();
        using (CipherStorageDevice cipher = new(store.Device, s_key))
        {
            cipher.RotateMasterKey(s_otherKey, reencryptFiles);
        }

        Assert.Equal(DatabaseEncryptionErrorCode.InvalidKey, OpenFailure(store.Device, s_key));
        store.Delete(Vault);
        Assert.Equal(DatabaseEncryptionErrorCode.InvalidKey, OpenFailure(store.Device, s_key));
        using CipherStorageDevice reopened = new(store.Device, s_otherKey);
        Assert.NotEmpty(reopened.ListFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RotateMasterKey_CutOffBetweenCopyAndVault_KeepsTheOldKey(bool reencryptFiles)
    {
        using WalTestStore store = CreateStore();
        using (CipherStorageDevice cipher = new(store.Device, s_key))
        {
            store.Device.RemainingMoves = 1;
            _ = Assert.Throws<IOException>(() => cipher.RotateMasterKey(s_otherKey, reencryptFiles));
            store.Device.RemainingMoves = null;
        }

        Assert.Equal(DatabaseEncryptionErrorCode.InvalidKey, OpenFailure(store.Device, s_otherKey));
        using (DatabaseDataSource db = store.Open())
        {
            Assert.Equal(WalTestStore.Ids(5UL), WalTestStore.ReadIds(db));
        }

        store.FlipBit(Vault, 50L);
        store.Open().Dispose();
    }

    private static WalTestStore CreateStore()
    {
        WalTestStore store = new(encrypted: true);
        using DatabaseDataSource db = store.Open();
        WalTestStore.Insert(db, 1UL, 5UL);
        return store;
    }

    private static DatabaseEncryptionErrorCode OpenFailure(IStorageDevice device, Bytes32 key)
        => Assert.Throws<DatabaseEncryptionException>(() => new CipherStorageDevice(device, key).Dispose()).ErrorCode;
}
