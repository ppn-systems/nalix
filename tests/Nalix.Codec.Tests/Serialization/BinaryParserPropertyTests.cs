// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Security.Cryptography;
using FsCheck;
using FsCheck.Fluent;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Tests.Serialization;

[Trait("Category", "Fuzz")]
public sealed class BinaryParserPropertyTests
{
    [Fact]
    public void TryDecrypt_ArbitraryUntrustedBytes_NeverThrowsAndRejectsMalformed()
    {
        byte[] key = new byte[32];
        RandomNumberGenerator.Fill(key);

        Property property = Prop.ForAll<byte[], byte[], bool>((envelope, aad, useSalsa) =>
        {
            byte[] untrusted = envelope ?? [];
            byte[] authData = aad ?? [];
            byte[] plaintext = new byte[Math.Max(64, untrusted.Length)];
            CipherSuiteType suite = useSalsa ? CipherSuiteType.Salsa20Poly1305 : CipherSuiteType.Chacha20Poly1305;

            bool ok = EnvelopeCipher.TryDecrypt(key, untrusted, plaintext, authData, suite, out int written, out _, out _);
            return !ok && written == 0;
        });

        Check.One(Config.QuickThrowOnFailure, property);
    }

    [Fact]
    public void EncryptAndTryDecrypt_ArbitraryPayloadAndAad_RoundTripsAndDetectsTampering()
    {
        byte[] key = new byte[32];
        RandomNumberGenerator.Fill(key);

        Property property = Prop.ForAll<byte[], byte[], (uint, ushort)>((rawPlaintext, rawAad, meta) =>
        {
            uint seq = meta.Item1;
            ushort flipIndex = meta.Item2;
            byte[] plaintext = rawPlaintext ?? [];
            if (plaintext.Length > 4096)
            {
                plaintext = plaintext[..4096];
            }

            byte[] aad = rawAad ?? [];
            int maxEnvelopeLength = EnvelopeCipher.HeaderSize + EnvelopeCipher.GetNonceLength(CipherSuiteType.Chacha20Poly1305)
                + plaintext.Length + EnvelopeCipher.GetTagLength(CipherSuiteType.Chacha20Poly1305);

            byte[] envelope = new byte[maxEnvelopeLength];
            EnvelopeCipher.Encrypt(key, plaintext, envelope, aad, seq, CipherSuiteType.Chacha20Poly1305, out int written);

            byte[] decrypted = new byte[plaintext.Length];
            bool ok = EnvelopeCipher.TryDecrypt(
                key,
                envelope.AsSpan(0, written),
                decrypted,
                aad,
                CipherSuiteType.Chacha20Poly1305,
                out int decWritten,
                out uint decSeq,
                out _);

            if (!ok || decWritten != plaintext.Length || decSeq != seq || !decrypted.AsSpan(0, decWritten).SequenceEqual(plaintext))
            {
                return false;
            }

            // Flip one bit anywhere inside the envelope and ensure authentication fails.
            envelope[flipIndex % written] ^= 0x01;
            bool tamperedOk = EnvelopeCipher.TryDecrypt(
                key,
                envelope.AsSpan(0, written),
                decrypted,
                aad,
                CipherSuiteType.Chacha20Poly1305,
                out _,
                out _,
                out _);

            return !tamperedOk;
        });

        Check.One(Config.QuickThrowOnFailure, property);
    }

    [Fact]
    public void Deserialize_ArbitraryUntrustedBytes_NeverThrowsUnexpectedException()
    {
        Property property = Prop.ForAll<byte[]>(raw =>
        {
            byte[] input = raw ?? [];

            return TryDeserialize<SessionInit>(input)
                && TryDeserialize<SessionChallenge>(input)
                && TryDeserialize<SessionProof>(input)
                && TryDeserialize<SessionEstablished>(input)
                && TryDeserialize<SessionResume>(input)
                && TryDeserialize<ProofOfWorkChallenge>(input)
                && TryDeserialize<ProofOfWorkProof>(input)
                && TryDeserialize<Control>(input);
        });

        Check.One(Config.QuickThrowOnFailure, property);
    }

    private static bool TryDeserialize<TPacket>(byte[] input)
        where TPacket : class, IDisposable, new()
    {
        try
        {
            TPacket? packet = LiteSerializer.Deserialize<TPacket>(input, out _);
            packet?.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is SerializationFailureException
                                       or ArgumentException
                                       or InvalidDataException
                                       or EndOfStreamException
                                       or InvalidOperationException)
        {
            return true;
        }
    }
}
