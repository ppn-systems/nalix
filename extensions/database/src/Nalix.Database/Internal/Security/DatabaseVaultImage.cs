// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Numerics;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Options;
using Nalix.Environment.Random;

namespace Nalix.Database.Internal.Security;

/// <summary>
/// The content of a key vault: the data key of the store, wrapped with a key that is derived from the master key.
/// </summary>
internal static class DatabaseVaultImage
{
    private const int PrefixSize = 28;
    private const int SaltOffset = 12;
    private const int SaltSize = 16;
    private const int PlaintextSize = 48;
    private const byte FormatVersion = 1;

    private static ReadOnlySpan<byte> VaultMagic => "NLXV"u8;
    private static ReadOnlySpan<byte> VaultCanary => "NLXVAULT"u8;
    private static ReadOnlySpan<byte> KekInfo => "nalix-db/vault/v1/kek"u8;

    public static byte[] Encode(Bytes32 masterKey, Bytes32 dek, ulong keyGeneration, CipherSuiteType suite, int pageSize)
    {
        byte[] image = new byte[PrefixSize + PlaintextSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite)];
        Span<byte> plaintext = stackalloc byte[PlaintextSize];
        Bytes32 kek = default;

        try
        {
            VaultMagic.CopyTo(image);
            image[4] = FormatVersion;
            image[5] = (byte)suite;
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(8, 4), pageSize);
            Csprng.Fill(image.AsSpan(SaltOffset, SaltSize));
            kek = DeriveKek(image, masterKey);

            dek.AsSpan().CopyTo(plaintext[..Bytes32.Size]);
            BinaryPrimitives.WriteUInt64LittleEndian(plaintext.Slice(32, 8), keyGeneration);
            VaultCanary.CopyTo(plaintext.Slice(40, 8));

            EnvelopeCipher.Encrypt(
                kek.AsSpan(),
                plaintext,
                image.AsSpan(PrefixSize),
                image.AsSpan(0, PrefixSize),
                unchecked((uint)keyGeneration),
                suite,
                out int written);

            return written == image.Length - PrefixSize
                ? image
                : throw new InvalidOperationException($"The key vault envelope has an unexpected length ({written}).");
        }
        finally
        {
            Bytes32.Wipe(ref kek);
            MemorySecurity.ZeroMemory(plaintext);
        }
    }

    public static DatabaseVaultFile.VaultState Decode(byte[] image, Bytes32 masterKey)
    {
        if (image.Length < PrefixSize || !EncryptionKeyGuards.ConstantTimeEquals(image.AsSpan(0, 4), VaultMagic))
        {
            throw Corrupted("is cut off or misses the expected magic header");
        }

        if (image[4] != FormatVersion)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.UnsupportedFormatVersion,
                $"The key vault declares unsupported format version {image[4]}.");
        }

        CipherSuiteType suite = (CipherSuiteType)image[5];
        if (!EncryptionKeyGuards.IsSupportedAeadSuite(suite))
        {
            throw Corrupted($"declares unsupported cipher suite '{suite}'");
        }

        int pageSize = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(8, 4));
        if (pageSize < DatabaseEncryptionOptions.MinPageSize ||
            pageSize > DatabaseEncryptionOptions.MaxPageSize ||
            !BitOperations.IsPow2(pageSize))
        {
            throw Corrupted($"declares invalid page size {pageSize}");
        }

        int expectedSize = PrefixSize + PlaintextSize + EncryptionKeyGuards.GetEnvelopeOverhead(suite);
        if (image.Length != expectedSize)
        {
            throw Corrupted($"length ({image.Length}) does not match expected size ({expectedSize})");
        }

        Span<byte> plaintext = stackalloc byte[PlaintextSize];
        Bytes32 kek = default;
        try
        {
            kek = DeriveKek(image, masterKey);
            if (!EnvelopeCipher.TryDecrypt(
                kek.AsSpan(),
                image.AsSpan(PrefixSize),
                plaintext,
                image.AsSpan(0, PrefixSize),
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
                throw Corrupted("has a decrypted payload that failed structural canary verification");
            }

            return new DatabaseVaultFile.VaultState(
                new Bytes32(plaintext[..Bytes32.Size]),
                BinaryPrimitives.ReadUInt64LittleEndian(plaintext.Slice(32, 8)),
                suite,
                pageSize);
        }
        finally
        {
            Bytes32.Wipe(ref kek);
            MemorySecurity.ZeroMemory(plaintext);
        }
    }

    /// <summary>
    /// Determines whether <paramref name="image"/> differs from the intact <paramref name="original"/> through damage, and not
    /// because it is another vault.
    /// </summary>
    /// <remarks>
    /// The salt, the wrapped key and the tag are 80 bytes that look random and change with every vault, so two vaults have hardly
    /// any of them in common. With 16 equal ones they are the same vault. Nothing here is secret.
    /// </remarks>
    public static bool IsDamagedVersionOf(ReadOnlySpan<byte> image, ReadOnlySpan<byte> original)
    {
        const int MinEqualBytes = 16;
        const int WrappedSize = 64;
        if (image.Length != original.Length || image.Length < PrefixSize + WrappedSize || image.SequenceEqual(original))
        {
            return false;
        }

        return CountEqual(image.Slice(SaltOffset, SaltSize), original.Slice(SaltOffset, SaltSize)) +
               CountEqual(image[^WrappedSize..], original[^WrappedSize..]) >= MinEqualBytes;
    }

    private static int CountEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        int equal = 0;
        for (int i = 0; i < left.Length; i++)
        {
            equal += left[i] == right[i] ? 1 : 0;
        }

        return equal;
    }

    private static Bytes32 DeriveKek(ReadOnlySpan<byte> image, Bytes32 masterKey)
    {
        Bytes32 prk = HkdfKeccak256.Extract(image.Slice(SaltOffset, SaltSize), masterKey.AsSpan());
        try
        {
            return HkdfKeccak256.Expand(prk, KekInfo);
        }
        finally
        {
            Bytes32.Wipe(ref prk);
        }
    }

    private static DatabaseEncryptionException Corrupted(string reason)
        => new(DatabaseEncryptionErrorCode.CorruptedVault, $"The key vault {reason}.");
}
