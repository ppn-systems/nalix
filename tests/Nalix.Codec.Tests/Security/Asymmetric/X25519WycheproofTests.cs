// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Text.Json;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Security.Asymmetric;

namespace Nalix.Codec.Tests.Security.Asymmetric;

[Trait("Category", "Wycheproof")]
public sealed class X25519WycheproofTests
{
    [Fact]
    public void Agreement_WithWycheproofVectors_MatchesAllExpectedResults()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", "Wycheproof", "x25519_test.json");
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
                byte[] publicBytes = Convert.FromHexString(tc.GetProperty("public").GetString()!);
                byte[] privateBytes = Convert.FromHexString(tc.GetProperty("private").GetString()!);
                byte[] sharedBytes = Convert.FromHexString(tc.GetProperty("shared").GetString()!);

                bool hasZeroOrLowOrderFlag = false;
                if (tc.TryGetProperty("flags", out JsonElement flagsElement))
                {
                    foreach (JsonElement flag in flagsElement.EnumerateArray())
                    {
                        string? flagValue = flag.GetString();
                        if (flagValue is "ZeroSharedSecret" or "LowOrderPublic")
                        {
                            hasZeroOrLowOrderFlag = true;
                        }
                    }
                }

                if (privateBytes.Length != 32 || publicBytes.Length != 32 || sharedBytes.Length != 32)
                {
                    Assert.Equal("invalid", result);
                    if (privateBytes.Length < 32)
                    {
                        Assert.Throws<ArgumentException>(() => new Bytes32(privateBytes));
                    }

                    if (publicBytes.Length < 32)
                    {
                        Assert.Throws<ArgumentException>(() => new Bytes32(publicBytes));
                    }

                    totalExecuted++;
                    continue;
                }

                Bytes32 expected = new(sharedBytes);
                Bytes32 actual;
                try
                {
                    actual = X25519.Agreement(new Bytes32(privateBytes), new Bytes32(publicBytes));
                }
                catch (InvalidOperationException) when (result == "invalid" || (result == "acceptable" && hasZeroOrLowOrderFlag))
                {
                    totalExecuted++;
                    continue;
                }

                if (result == "valid")
                {
                    Assert.True(actual == expected, $"Wycheproof X25519 tcId={tcId} failed valid agreement.");
                }
                else if (result == "acceptable")
                {
                    Assert.True(actual == expected, $"Wycheproof X25519 tcId={tcId} failed acceptable agreement.");
                    if (hasZeroOrLowOrderFlag)
                    {
                        Assert.True(actual.IsZero, $"Wycheproof X25519 tcId={tcId} low-order/zero shared secret must be zero.");
                    }
                }
                else
                {
                    Assert.Equal("invalid", result);
                    Assert.True(actual != expected || actual.IsZero, $"Wycheproof X25519 tcId={tcId} invalid vector unexpectedly matched non-zero secret.");
                }

                totalExecuted++;
            }
        }

        Assert.True(totalExecuted >= 500, $"Expected >= 500 Wycheproof X25519 vectors, executed {totalExecuted}.");
    }
}
