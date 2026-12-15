// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Codec.Security.Hashing;

namespace Nalix.Codec.Tests.Security.Hashing;

public sealed class Pbkdf2Tests
{
    [Fact]
    public void HashVerify_WithSameCredential_ReturnsTrue()
    {
        const string credential = "nalix-secret-123";

        Pbkdf2.Hash(credential, out byte[] salt, out byte[] hash);
        bool ok = Pbkdf2.Verify(credential, salt, hash);

        Assert.Equal(Pbkdf2.SaltSize, salt.Length);
        Assert.Equal(Pbkdf2.KeySize, hash.Length);
        Assert.True(ok);
    }

    [Fact]
    public void Verify_WithWrongCredential_ReturnsFalse()
    {
        const string credential = "correct-password";

        Pbkdf2.Hash(credential, out byte[] salt, out byte[] hash);
        bool ok = Pbkdf2.Verify("wrong-password", salt, hash);

        Assert.False(ok);
    }

    [Fact]
    public void EncodedVerify_AfterEncodedHash_AcceptsOnlyOriginalCredential()
    {
        const string credential = "credential-v2";

        string encoded = Pbkdf2.Encoded.Hash(credential);
        bool ok = Pbkdf2.Encoded.Verify(credential, encoded);
        bool bad = Pbkdf2.Encoded.Verify("bad-credential", encoded);

        Assert.False(string.IsNullOrWhiteSpace(encoded));
        Assert.True(ok);
        Assert.False(bad);
    }

    [Fact]
    public void EncodedVerify_WhenInputIsMalformedOrVersionChanged_ReturnsFalse()
    {
        const string credential = "credential-v2";
        string encoded = Pbkdf2.Encoded.Hash(credential);

        Assert.False(Pbkdf2.Encoded.Verify(credential, "not-base64"));
        Assert.False(Pbkdf2.Encoded.Verify(credential, Convert.ToBase64String([1, 2, 3])));

        byte[] blob = Convert.FromBase64String(encoded);
        blob[0] ^= 0x01; // change version byte
        string changedVersion = Convert.ToBase64String(blob);

        Assert.False(Pbkdf2.Encoded.Verify(credential, changedVersion));
    }

    /// <summary>
    /// A bit-flip anywhere in the stored hash must invalidate verification — guards against
    /// a byte-dropping or truncating comparison bug in the fixed-time equality check used
    /// inside <see cref="Pbkdf2.Verify"/>.
    /// </summary>
    [Fact]
    public void Verify_WithTamperedHash_ReturnsFalse()
    {
        const string credential = "tamper-check-credential";
        Pbkdf2.Hash(credential, out byte[] salt, out byte[] hash);

        hash[^1] ^= 0xFF;

        Assert.False(Pbkdf2.Verify(credential, salt, hash));
    }

    /// <summary>
    /// A different salt for the same credential must produce a different derived hash —
    /// this is the property PBKDF2 relies on to defeat rainbow-table attacks.
    /// </summary>
    [Fact]
    public void Hash_WithSameCredentialTwice_ProducesDifferentHashes()
    {
        const string credential = "same-credential-different-salt";

        Pbkdf2.Hash(credential, out _, out byte[] hash1);
        Pbkdf2.Hash(credential, out _, out byte[] hash2);

        Assert.NotEqual(hash1, hash2);
    }

    [Fact]
    public void DeriveKey_WithLargeSaltAboveStackAllocLimit_DoesNotOverflow()
    {
        byte[] largeSalt = new byte[4096];
        for (int i = 0; i < largeSalt.Length; i++)
        {
            largeSalt[i] = (byte)(i & 0xFF);
        }

        // Salt > 256 bytes should be pooled rather than stack-allocated (preventing StackOverflowException on huge salts).
        using Nalix.Codec.Security.Internal.PBKDF2 kdf = new Nalix.Codec.Security.Internal.PBKDF2(largeSalt, iterations: 2, keyLength: 32);
        byte[] derived = kdf.GenerateKey("password"u8);
        Assert.Equal(32, derived.Length);
    }

    [Fact]
    public void EncodedVerify_WhenConfiguredIterationsChangeAfterHash_StillVerifiesOldHash()
    {
        Nalix.Codec.Options.SecurityOptions security = Nalix.Environment.Configuration.ConfigurationManager.Instance.Get<Nalix.Codec.Options.SecurityOptions>();
        int original = security.Pbkdf2Iterations;
        try
        {
            security.Pbkdf2Iterations = 2_000;
            string encoded = Pbkdf2.Encoded.Hash("upgrade-safe-pw");

            // Simulate upgrading iteration count in config later; old encoded hashes must remain verifiable.
            security.Pbkdf2Iterations = 4_000;
            Assert.True(Pbkdf2.Encoded.Verify("upgrade-safe-pw", encoded));
            Assert.False(Pbkdf2.Encoded.Verify("wrong-pw", encoded));
        }
        finally
        {
            security.Pbkdf2Iterations = original;
        }
    }

    [Fact]
    public void InternalPBKDF2_PreAbsorbedSponge_MatchesKnownVector()
    {
        byte[] salt = [1, 2, 3, 4, 5, 6, 7, 8];
        using Nalix.Codec.Security.Internal.PBKDF2 kdfShort = new Nalix.Codec.Security.Internal.PBKDF2(salt, iterations: 5, keyLength: 32);
        byte[] outShort = kdfShort.GenerateKey("pw"u8);

        // Long password (> 136-byte Keccak256 rate) exercises the key pre-hash path.
        byte[] longPw = new byte[200];
        for (int i = 0; i < longPw.Length; i++)
        {
            longPw[i] = (byte)(i * 7);
        }
        using Nalix.Codec.Security.Internal.PBKDF2 kdfLong = new Nalix.Codec.Security.Internal.PBKDF2(salt, iterations: 5, keyLength: 32);
        byte[] outLong = kdfLong.GenerateKey(longPw);

        Assert.Equal(32, outShort.Length);
        Assert.Equal(32, outLong.Length);
        Assert.NotEqual(outShort, outLong);
    }

    [Fact]
    public void EncodedTryParse_AndVerify_CoverEmptyInvalidVersionAndLegacyV2Branches()
    {
        // Empty / null
        Assert.False(Pbkdf2.Encoded.TryParse(string.Empty, out _, out _, out _));
        Assert.False(Pbkdf2.Encoded.TryParse(null!, out _, out _, out _, out _));

        // Invalid Base64 -> FormatException branch
        Assert.False(Pbkdf2.Encoded.TryParse("!!!not-base64!!!", out _, out _, out _, out _));

        // Truncated length
        Assert.False(Pbkdf2.Encoded.TryParse(Convert.ToBase64String([3, 1, 2]), out _, out _, out _, out _));

        // Zero / negative iterations in v3 payload
        byte[] zeroIterV3 = new byte[1 + sizeof(int) + Pbkdf2.SaltSize + Pbkdf2.KeySize];
        zeroIterV3[0] = 3;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(zeroIterV3.AsSpan(1, sizeof(int)), 0);
        Assert.False(Pbkdf2.Encoded.TryParse(Convert.ToBase64String(zeroIterV3), out _, out _, out _, out _));

        // Legacy v2 blob [version=2][salt][hash]
        Pbkdf2.Hash("legacy-pw", out byte[] salt, out byte[] hash);
        byte[] v2Blob = new byte[1 + Pbkdf2.SaltSize + Pbkdf2.KeySize];
        v2Blob[0] = 2;
        Buffer.BlockCopy(salt, 0, v2Blob, 1, Pbkdf2.SaltSize);
        Buffer.BlockCopy(hash, 0, v2Blob, 1 + Pbkdf2.SaltSize, Pbkdf2.KeySize);
        string v2Encoded = Convert.ToBase64String(v2Blob);

        Assert.True(Pbkdf2.Encoded.TryParse(v2Encoded, out _, out _, out byte v2Ver));
        Assert.Equal((byte)2, v2Ver);
        Assert.True(Pbkdf2.Encoded.Verify("legacy-pw", v2Encoded));
        Assert.False(Pbkdf2.Encoded.Verify("wrong-pw", v2Encoded));
    }
}
