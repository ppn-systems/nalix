// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Primitives;
using Nalix.Database.Abstractions.Exceptions;

namespace Nalix.Database.Internal.Security;

internal static class EncryptionKeyGuards
{
    public static void ValidateMasterKey(ReadOnlySpan<byte> masterKey)
    {
        if (masterKey.Length != Bytes32.Size)
        {
            throw new ArgumentException($"Master key must be exactly {Bytes32.Size} bytes.", nameof(masterKey));
        }

        byte acc = 0;
        for (int i = 0; i < masterKey.Length; i++)
        {
            acc |= masterKey[i];
        }

        if (acc == 0)
        {
            throw new DatabaseEncryptionException(
                DatabaseEncryptionErrorCode.InvalidConfiguration,
                "Master key must not be all zeros.");
        }
    }

    public static void ValidateMasterKey(Bytes32 masterKey)
    {
        Span<byte> copy = stackalloc byte[Bytes32.Size];
        try
        {
            masterKey.AsSpan().CopyTo(copy);
            ValidateMasterKey(copy);
        }
        finally
        {
            MemorySecurity.ZeroMemory(copy);
        }
    }

    public static bool IsSupportedAeadSuite(CipherSuiteType suite)
        => suite is CipherSuiteType.Chacha20Poly1305 or CipherSuiteType.Salsa20Poly1305;

    public static int GetEnvelopeOverhead(CipherSuiteType suite)
        => EnvelopeCipher.HeaderSize + EnvelopeCipher.GetNonceLength(suite) + EnvelopeCipher.GetTagLength(suite);

    public static bool ConstantTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        int diff = 0;
        for (int i = 0; i < left.Length; i++)
        {
            diff |= left[i] ^ right[i];
        }

        return diff == 0;
    }
}
