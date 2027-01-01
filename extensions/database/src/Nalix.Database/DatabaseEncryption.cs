// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Security;
using Nalix.Database.Storage;

namespace Nalix.Database;

/// <summary>
/// Provides offline key-vault inspection, verification, and key-rotation utilities for encrypted <c>Nalix.Database</c> directories and storage devices.
/// </summary>
public static class DatabaseEncryption
{
    /// <summary>
    /// Determines whether <paramref name="directoryPath"/> exists and contains an encrypted database key vault (<c>db.vault</c> or its copy <c>db.vault.bak</c>).
    /// </summary>
    /// <param name="directoryPath">The directory path to inspect.</param>
    /// <returns><see langword="true"/> if either file exists inside <paramref name="directoryPath"/>; otherwise, <see langword="false"/>.</returns>
    public static bool IsEncryptedDirectory(string directoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);

        if (!Directory.Exists(directoryPath))
        {
            return false;
        }

        return File.Exists(Path.Combine(directoryPath, DatabaseVaultFile.VaultFileName)) ||
            File.Exists(Path.Combine(directoryPath, DatabaseVaultFile.VaultBackupFileName));
    }

    /// <summary>
    /// Determines whether <paramref name="device"/> is encrypted (either a <see cref="CipherStorageDevice"/> or contains <c>db.vault</c> or its copy).
    /// </summary>
    /// <param name="device">The storage device to inspect.</param>
    /// <returns><see langword="true"/> if the storage is encrypted; otherwise, <see langword="false"/>.</returns>
    public static bool IsEncryptedStorage(IStorageDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device is CipherStorageDevice || DatabaseVaultFile.Exists(device);
    }

    /// <summary>
    /// Verifies whether <paramref name="masterKey"/> successfully authenticates the <c>db.vault</c> inside <paramref name="directoryPath"/>.
    /// </summary>
    /// <param name="directoryPath">The encrypted database directory path.</param>
    /// <param name="masterKey">The candidate 32-byte master key.</param>
    /// <returns><see langword="true"/> if <c>db.vault</c> exists and <paramref name="masterKey"/> unlocks it; otherwise, <see langword="false"/>.</returns>
    public static bool VerifyKey(string directoryPath, Bytes32 masterKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        EncryptionKeyGuards.ValidateMasterKey(masterKey);

        if (!IsEncryptedDirectory(directoryPath))
        {
            return false;
        }

        using FileSystemStorageDevice fs = new(directoryPath, restrictFilePermissions: false);
        return DatabaseVaultFile.TryVerifyKey(fs, masterKey);
    }

    /// <summary>
    /// Verifies whether <paramref name="masterKey"/> successfully authenticates the <c>db.vault</c> on <paramref name="device"/>.
    /// </summary>
    /// <param name="device">The underlying storage device containing <c>db.vault</c>.</param>
    /// <param name="masterKey">The candidate 32-byte master key.</param>
    /// <returns><see langword="true"/> if <c>db.vault</c> exists and <paramref name="masterKey"/> unlocks it; otherwise, <see langword="false"/>.</returns>
    public static bool VerifyKey(IStorageDevice device, Bytes32 masterKey)
    {
        ArgumentNullException.ThrowIfNull(device);
        EncryptionKeyGuards.ValidateMasterKey(masterKey);

        IStorageDevice target = device is CipherStorageDevice cipher
            ? cipher.GetInnerDeviceForVerification()
            : device;

        return DatabaseVaultFile.TryVerifyKey(target, masterKey);
    }

    /// <summary>
    /// Rotates the master key for an offline encrypted database directory.
    /// </summary>
    /// <param name="directoryPath">The encrypted database directory path.</param>
    /// <param name="currentMasterKey">The current 32-byte master key.</param>
    /// <param name="newMasterKey">The new 32-byte master key.</param>
    /// <param name="reencryptFiles">
    /// <see langword="false"/> to re-wrap the existing DEK in <c>db.vault</c>;
    /// <see langword="true"/> to generate a new DEK and re-encrypt all database files on disk.
    /// </param>
    public static void RotateMasterKey(
        string directoryPath,
        Bytes32 currentMasterKey,
        Bytes32 newMasterKey,
        bool reencryptFiles = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        EncryptionKeyGuards.ValidateMasterKey(currentMasterKey);
        EncryptionKeyGuards.ValidateMasterKey(newMasterKey);

        if (!IsEncryptedDirectory(directoryPath))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedVault,
                $"Directory '{directoryPath}' does not contain an encrypted database vault ('{DatabaseVaultFile.VaultFileName}').");
        }

        using FileSystemStorageDevice fs = new(directoryPath, restrictFilePermissions: true);
        using IDisposable dirLock = fs.AcquireExclusiveLock();
        using CipherStorageDevice cipher = new(fs, currentMasterKey);
        cipher.RotateMasterKey(newMasterKey, reencryptFiles);
    }
}
