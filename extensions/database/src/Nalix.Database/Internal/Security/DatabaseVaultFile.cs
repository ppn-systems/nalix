// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Storage;
using Nalix.Environment.Hashing;

namespace Nalix.Database.Internal.Security;

/// <summary>
/// Keeps the key vault (<c>db.vault</c>) and a copy of it (<c>db.vault.bak</c>), because without the vault nothing in the
/// store can be read.
/// </summary>
/// <remarks>
/// The copy ends with an XxHash32 of its content, which needs no key. It tells a damaged vault from a wrong key, and it is no
/// protection: the vault authenticates itself. The copy is used only when the vault is missing, unreadable or a damaged
/// version of that same copy. A copy of another vault, which a cut-off key rotation can leave, is never used.
/// </remarks>
internal static class DatabaseVaultFile
{
    public const string VaultFileName = "db.vault";
    public const string VaultBackupFileName = "db.vault.bak";
    public const string VaultTempFileName = "db.vault.tmp";
    public const string MigrationTempSuffix = ".encmig.tmp";

    private const int ChecksumSize = sizeof(uint);
    private const int MaxFileSize = 513;

    internal readonly struct VaultState(Bytes32 dek, ulong keyGeneration, CipherSuiteType cipherSuite, int pageSize)
    {
        public Bytes32 Dek { get; } = dek;

        public ulong KeyGeneration { get; } = keyGeneration;

        public CipherSuiteType CipherSuite { get; } = cipherSuite;

        public int PageSize { get; } = pageSize;
    }

    public static bool IsReservedFileName(string relativePath)
    {
        ReadOnlySpan<char> trimmed = relativePath.AsSpan().Trim();
        int lastSep = trimmed.LastIndexOfAny('/', '\\');
        ReadOnlySpan<char> fileName = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;

        return fileName.Equals(VaultFileName, StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(VaultBackupFileName, StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(VaultTempFileName, StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(FileSystemStorageDevice.LockFileName, StringComparison.OrdinalIgnoreCase) ||
               fileName.EndsWith(MigrationTempSuffix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWalSegmentFileName(string relativePath)
    {
        ReadOnlySpan<char> trimmed = relativePath.AsSpan().Trim();
        int lastSep = trimmed.LastIndexOfAny('/', '\\');
        ReadOnlySpan<char> fileName = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;

        if (fileName.EndsWith(MigrationTempSuffix, StringComparison.OrdinalIgnoreCase))
        {
            fileName = fileName[..^MigrationTempSuffix.Length];
        }

        return fileName.StartsWith("wal_", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".seg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Determines whether the store has a vault, or the copy of one that is missing.</summary>
    public static bool Exists(IStorageDevice inner)
        => inner.FileExists(VaultFileName) || inner.FileExists(VaultBackupFileName);

    /// <summary>Replaces the vault and its copy, each of them atomically.</summary>
    public static void Write(
        IStorageDevice inner,
        Bytes32 masterKey,
        Bytes32 dek,
        ulong keyGeneration,
        CipherSuiteType suite,
        int pageSize)
    {
        byte[] image = DatabaseVaultImage.Encode(masterKey, dek, keyGeneration, suite, pageSize);
        if (!inner.FileExists(VaultFileName))
        {
            // A new vault decides that the store is encrypted, so its copy must not appear before it.
            WriteAtomic(inner, VaultFileName, image);
            TryWriteBackup(inner, image);
            return;
        }

        // The copy first: once the new vault is in place, no copy that the replaced master key opens may be left.
        WriteBackup(inner, image);
        WriteAtomic(inner, VaultFileName, image);
    }

    /// <summary>
    /// Unwraps the vault, or its copy when the vault is missing or damaged.
    /// </summary>
    /// <param name="inner">The device that holds the files.</param>
    /// <param name="masterKey">The master key.</param>
    /// <param name="repair">Whether a missing, damaged or outdated file of the two is written again. A failure to do so is ignored.</param>
    public static VaultState Open(IStorageDevice inner, Bytes32 masterKey, bool repair)
    {
        byte[]? vault = null;
        Exception failure;
        try
        {
            vault = Load(inner, VaultFileName);
            VaultState state = DatabaseVaultImage.Decode(vault, masterKey);
            if (repair && !vault.AsSpan().SequenceEqual(TryLoadBackup(inner)))
            {
                TryWriteBackup(inner, vault);
            }

            return state;
        }
        catch (DatabaseEncryptionException ex)
        {
            failure = ex;
        }
        catch (IOException ex)
        {
            failure = ex;
        }

        // A vault that is well formed, or of a newer version, is damaged only when the copy shows it.
        bool needsProof = failure is DatabaseEncryptionException
        {
            ErrorCode: DatabaseEncryptionErrorCode.InvalidKey or DatabaseEncryptionErrorCode.UnsupportedFormatVersion
        };
        byte[]? backup = TryLoadBackup(inner);
        if (backup is null || (needsProof && !DatabaseVaultImage.IsDamagedVersionOf(vault, backup)))
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        VaultState restored = DatabaseVaultImage.Decode(backup, masterKey);
        if (repair && failure is DatabaseEncryptionException)
        {
            try
            {
                WriteAtomic(inner, VaultFileName, backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The copy opened the store; the next open tries again.
            }
        }

        return restored;
    }

    public static bool TryVerifyKey(IStorageDevice inner, Bytes32 masterKey)
    {
        if (!Exists(inner))
        {
            return false;
        }

        Bytes32 dek = default;
        try
        {
            VaultState state = Open(inner, masterKey, repair: false);
            dek = state.Dek;
            return true;
        }
        catch (Exception ex) when (ex is DatabaseEncryptionException or IOException)
        {
            return false;
        }
        finally
        {
            Bytes32.Wipe(ref dek);
        }
    }

    private static byte[] Load(IStorageDevice inner, string fileName)
    {
        if (!inner.FileExists(fileName))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedVault,
                $"Key vault '{fileName}' is missing.");
        }

        using IStorageFile file = inner.OpenFile(fileName, writable: false);
        byte[] raw = new byte[(int)Math.Min(file.Length, MaxFileSize)];
        return StorageFileIO.TryReadExactly(file, 0L, raw)
            ? raw
            : throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedVault,
                $"Key vault '{fileName}' could not be read completely.");
    }

    /// <summary>Reads the copy without its checksum, or returns <see langword="null"/> when it is missing or damaged.</summary>
    private static byte[]? TryLoadBackup(IStorageDevice inner)
    {
        try
        {
            byte[] raw = Load(inner, VaultBackupFileName);
            int length = raw.Length - ChecksumSize;
            return length > 0 && XxHash32.Compute(raw.AsSpan(0, length)) == BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(length))
                ? raw[..length]
                : null;
        }
        catch (Exception ex) when (ex is DatabaseEncryptionException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryWriteBackup(IStorageDevice inner, byte[] image)
    {
        try
        {
            WriteBackup(inner, image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The vault itself is intact; the next open tries again.
        }
    }

    private static void WriteBackup(IStorageDevice inner, byte[] image)
    {
        byte[] raw = new byte[image.Length + ChecksumSize];
        image.CopyTo(raw, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(image.Length), XxHash32.Compute(image));
        WriteAtomic(inner, VaultBackupFileName, raw);
    }

    private static void WriteAtomic(IStorageDevice inner, string fileName, byte[] content)
    {
        using (IStorageFile tempFile = inner.OpenFile(VaultTempFileName, writable: true, truncate: true))
        {
            tempFile.WriteAt(0L, content);
            tempFile.Flush(flushToDisk: true);
        }

        inner.MoveFile(VaultTempFileName, fileName, overwrite: true);
    }
}
