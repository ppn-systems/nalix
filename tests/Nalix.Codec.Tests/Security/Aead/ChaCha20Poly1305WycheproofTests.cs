// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Text.Json;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.Security.Aead;

namespace Nalix.Codec.Tests.Security.Aead;

[Trait("Category", "Wycheproof")]
public sealed class ChaCha20Poly1305WycheproofTests
{
    [Fact]
    public void EncryptAndDecrypt_WithWycheproofVectors_MatchesAllExpectedResults()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", "Wycheproof", "chacha20_poly1305_test.json");
        Assert.True(File.Exists(path), $"Wycheproof test vector file not found at '{path}'.");

        using FileStream stream = File.OpenRead(path);
        using JsonDocument doc = JsonDocument.Parse(stream);

        int totalExecuted = 0;

        foreach (JsonElement group in doc.RootElement.GetProperty("testGroups").EnumerateArray())
        {
            foreach (JsonElement tc in group.GetProperty("tests").EnumerateArray())
            {
                int tcId = tc.GetProperty("tcId").GetInt32();
                string result = tc.GetProperty("result").GetString()!;
                byte[] key = Convert.FromHexString(tc.GetProperty("key").GetString()!);
                byte[] iv = Convert.FromHexString(tc.GetProperty("iv").GetString()!);
                byte[] aad = Convert.FromHexString(tc.GetProperty("aad").GetString()!);
                byte[] msg = Convert.FromHexString(tc.GetProperty("msg").GetString()!);
                byte[] ct = Convert.FromHexString(tc.GetProperty("ct").GetString()!);
                byte[] tag = Convert.FromHexString(tc.GetProperty("tag").GetString()!);

                if (result == "valid")
                {
                    byte[] actualCt = new byte[msg.Length];
                    byte[] actualTag = new byte[ChaCha20Poly1305.TagSize];
                    int encWritten = ChaCha20Poly1305.Encrypt(key, iv, msg, aad, actualCt, actualTag);

                    Assert.Equal(msg.Length, encWritten);
                    Assert.Equal(ct, actualCt);
                    Assert.Equal(tag, actualTag);

                    byte[] actualPt = new byte[ct.Length];
                    int decWritten = ChaCha20Poly1305.Decrypt(key, iv, ct, aad, tag, actualPt);

                    Assert.Equal(msg.Length, decWritten);
                    Assert.Equal(msg, actualPt);
                }
                else
                {
                    Assert.Equal("invalid", result);

                    byte[] actualPt = new byte[ct.Length];
                    if (key.Length != 32 || iv.Length != 12 || tag.Length != ChaCha20Poly1305.TagSize)
                    {
                        Exception? ex = Record.Exception(() => ChaCha20Poly1305.Decrypt(key, iv, ct, aad, tag, actualPt));
                        Assert.True(
                            ex is ArgumentException or CipherException,
                            $"Wycheproof ChaCha20-Poly1305 tcId={tcId} expected ArgumentException/CipherException, got {ex?.GetType().Name ?? "none"}.");
                    }
                    else
                    {
                        int decWritten = ChaCha20Poly1305.Decrypt(key, iv, ct, aad, tag, actualPt);
                        Assert.Equal(-1, decWritten);
                    }
                }

                totalExecuted++;
            }
        }

        Assert.True(totalExecuted >= 300, $"Expected >= 300 Wycheproof ChaCha20-Poly1305 vectors, executed {totalExecuted}.");
    }
}
