// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Numerics;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;
using Nalix.Environment.Random;

namespace Nalix.Database.Internal.Security;

internal static class DatabaseVaultFile
{
    public const string VaultFileName = "db.vault";
    public const string VaultTempFileName = "db.vault.tmp";
    public const string MigrationTempSuffix = ".encmig.tmp";

    private const int PrefixSize = 28;
    private const int SaltSize = 16;
    private const int PlaintextSize = 48;
    private const byte FormatVersion = 1;

    private static ReadOnlySpan<byte> VaultMagic => "NLXV"u8;
    private static ReadOnlySpan<byte> VaultCanary => "NLXVAULT"u8;
    private static ReadOnlySpan<byte> KekInfo => "nalix-db/vault/v1/kek"u8;

    public readonly struct VaultState(Bytes32 dek, ulong keyGeneration, CipherSuiteType cipherSuite, int pageSize)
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

    public static void WriteAtomic(
        IStorageDevice inner,
        Bytes32 masterKey,
        Bytes32 dek,
        ulong keyGeneration,
        CipherSuiteType suite,
        int pageSize)
    {
        int envelopeSize = PlaintextSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite);
        int totalSize = PrefixSize + envelopeSize;

        Span<byte> vaultBuffer = stackalloc byte[totalSize];
        Span<byte> plaintext = stackalloc byte[PlaintextSize];
        Bytes32 prk = default;
        Bytes32 kek = default;

        try
        {
            VaultMagic.CopyTo(vaultBuffer[..4]);
            vaultBuffer[4] = FormatVersion;
            vaultBuffer[5] = (byte)suite;
            BinaryPrimitives.WriteUInt16LittleEndian(vaultBuffer.Slice(6, 2), 0);
            BinaryPrimitives.WriteInt32LittleEndian(vaultBuffer.Slice(8, 4), pageSize);

            Span<byte> salt = vaultBuffer.Slice(12, SaltSize);
            Csprng.Fill(salt);

            prk = HkdfKeccak256.Extract(salt, masterKey.AsSpan());
            kek = HkdfKeccak256.Expand(prk, KekInfo);

            dek.AsSpan().CopyTo(plaintext[..Bytes32.Size]);
            BinaryPrimitives.WriteUInt64LittleEndian(plaintext.Slice(32, 8), keyGeneration);
            VaultCanary.CopyTo(plaintext.Slice(40, 8));

            EnvelopeCipher.Encrypt(
                kek.AsSpan(),
                plaintext,
                vaultBuffer.Slice(PrefixSize, envelopeSize),
                vaultBuffer[..PrefixSize],
                unchecked((uint)keyGeneration),
                suite,
                out int written);

            using (IStorageFile tempFile = inner.OpenFile(VaultTempFileName, writable: true, truncate: true))
            {
                tempFile.WriteAt(0L, vaultBuffer[..(PrefixSize + written)]);
                tempFile.Flush(flushToDisk: true);
            }

            inner.MoveFile(VaultTempFileName, VaultFileName, overwrite: true);
        }
        finally
        {
            Bytes32.Wipe(ref prk);
            Bytes32.Wipe(ref kek);
            MemorySecurity.ZeroMemory(plaintext);
            MemorySecurity.ZeroMemory(vaultBuffer);
        }
    }

    public static VaultState ReadAndUnwrap(IStorageDevice inner, Bytes32 masterKey)
    {
        byte[] raw;
        using (IStorageFile file = inner.OpenFile(VaultFileName, writable: false))
        {
            long len = file.Length;
            if (len < PrefixSize || len > 512)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.CorruptedVault,
                    $"Key vault '{VaultFileName}' has an invalid length ({len} bytes).");
            }

            raw = new byte[(int)len];
            int totalRead = 0;
            while (totalRead < raw.Length)
            {
                int read = file.ReadAt(totalRead, raw.AsSpan(totalRead));
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead != raw.Length)
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.CorruptedVault,
                    $"Key vault '{VaultFileName}' could not be read completely.");
            }
        }

        if (!EncryptionKeyGuards.ConstantTimeEquals(raw.AsSpan(0, 4), VaultMagic))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedVault,
                $"Key vault '{VaultFileName}' is missing the expected magic header.");
        }

        byte version = raw[4];
        if (version != FormatVersion)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.UnsupportedFormatVersion,
                $"Key vault '{VaultFileName}' declares unsupported format version {version}.");
        }

        CipherSuiteType suite = (CipherSuiteType)raw[5];
        if (!EncryptionKeyGuards.IsSupportedAeadSuite(suite))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedVault,
                $"Key vault '{VaultFileName}' declares unsupported cipher suite '{suite}'.");
        }

        int pageSize = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8, 4));
        if (pageSize < DatabaseEncryptionOptions.MinPageSize ||
            pageSize > DatabaseEncryptionOptions.MaxPageSize ||
            !BitOperations.IsPow2(pageSize))
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedVault,
                $"Key vault '{VaultFileName}' declares invalid page size {pageSize}.");
        }

        int expectedSize = PrefixSize + PlaintextSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite);
        if (raw.Length != expectedSize)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.CorruptedVault,
                $"Key vault '{VaultFileName}' length ({raw.Length}) does not match expected size ({expectedSize}).");
        }

        Span<byte> plaintext = stackalloc byte[PlaintextSize];
        Bytes32 prk = default;
        Bytes32 kek = default;

        try
        {
            ReadOnlySpan<byte> salt = raw.AsSpan(12, SaltSize);
            prk = HkdfKeccak256.Extract(salt, masterKey.AsSpan());
            kek = HkdfKeccak256.Expand(prk, KekInfo);

            if (!EnvelopeCipher.TryDecrypt(
                kek.AsSpan(),
                raw.AsSpan(PrefixSize),
                plaintext,
                raw.AsSpan(0, PrefixSize),
                suite,
                out int written,
                out _))
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.InvalidKey,
                    "The supplied master key failed to authenticate the database key vault.");
            }

            if (written != PlaintextSize || !EncryptionKeyGuards.ConstantTimeEquals(plaintext.Slice(40, 8), VaultCanary))
            {
                throw new DatabaseEncryptionException(
                    DatabaseEncryptionErrorCode.CorruptedVault,
                    "The decrypted key vault payload failed structural canary verification.");
            }

            Bytes32 dek = new(plaintext[..Bytes32.Size]);
            ulong generation = BinaryPrimitives.ReadUInt64LittleEndian(plaintext.Slice(32, 8));
            return new VaultState(dek, generation, suite, pageSize);
        }
        finally
        {
            Bytes32.Wipe(ref prk);
            Bytes32.Wipe(ref kek);
            MemorySecurity.ZeroMemory(plaintext);
        }
    }

    public static bool TryVerifyKey(IStorageDevice inner, Bytes32 masterKey)
    {
        if (!inner.FileExists(VaultFileName))
        {
            return false;
        }

        Bytes32 dek = default;
        try
        {
            VaultState state = ReadAndUnwrap(inner, masterKey);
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
}
