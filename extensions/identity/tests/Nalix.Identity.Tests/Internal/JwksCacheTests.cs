// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using Nalix.Identity.Internal;
using Nalix.Identity.Tests.TestSupport;

namespace Nalix.Identity.Tests.Internal;

public sealed class JwksCacheTests
{
    [Fact]
    public async Task GetKey_WhenKeyIsCached_DoesNotRefetchBeforeTtlExpires()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("k1");
        string jwks = signer.BuildJwksJson();
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, jwks));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        using JwksCache cache = new(
            httpClient,
            new Uri("https://jwks.example.test/certs"),
            time,
            TimeSpan.FromHours(12),
            TimeSpan.FromMinutes(5));

        JwksKey? first = await cache.GetKeyAsync("k1");
        time.Advance(TimeSpan.FromHours(1));
        JwksKey? second = await cache.GetKeyAsync("k1");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task GetKey_WhenUnknownKidRepeatedInsideCooldown_ThrottlesOutboundFetches()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("k1");
        string jwks = signer.BuildJwksJson();
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, jwks));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        using JwksCache cache = new(
            httpClient,
            new Uri("https://jwks.example.test/certs"),
            time,
            TimeSpan.FromHours(12),
            TimeSpan.FromMinutes(5));

        Assert.NotNull(await cache.GetKeyAsync("k1"));
        Assert.Null(await cache.GetKeyAsync("unknown-1"));
        Assert.Null(await cache.GetKeyAsync("unknown-2"));
        Assert.Equal(1, handler.CallCount);

        time.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(await cache.GetKeyAsync("unknown-3"));
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task GetKey_WhenTtlExpires_RefreshesKeysFromEndpoint()
    {
        using JwtTestSigner signer1 = JwtTestSigner.CreateRsa("k1");
        using JwtTestSigner signer2 = JwtTestSigner.CreateEcP256("k2");
        string currentJwks = signer1.BuildJwksJson();
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, currentJwks));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        using JwksCache cache = new(
            httpClient,
            new Uri("https://jwks.example.test/certs"),
            time,
            TimeSpan.FromHours(2),
            TimeSpan.FromMinutes(5));

        Assert.NotNull(await cache.GetKeyAsync("k1"));

        currentJwks = signer2.BuildJwksJson();
        time.Advance(TimeSpan.FromHours(3));
        JwksKey? refreshed = await cache.GetKeyAsync("k2");

        Assert.NotNull(refreshed);
        Assert.False(refreshed.IsRsa);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public void ParseJwks_WhenRsaModulusBelow2048Bits_RejectsWeakKey()
    {
        using System.Security.Cryptography.RSA weakRsa = System.Security.Cryptography.RSA.Create(1024);
        System.Security.Cryptography.RSAParameters parameters = weakRsa.ExportParameters(includePrivateParameters: false);
        string n = System.Buffers.Text.Base64Url.EncodeToString(parameters.Modulus!);
        string e = System.Buffers.Text.Base64Url.EncodeToString(parameters.Exponent!);
        string json = $$"""{"keys":[{"kid":"weak-1","kty":"RSA","use":"sig","n":"{{n}}","e":"{{e}}"}]}""";

        System.Collections.Frozen.FrozenDictionary<string, JwksKey> parsed =
            JwksCache.ParseJwks(System.Text.Encoding.UTF8.GetBytes(json));

        Assert.Empty(parsed);
    }

    [Fact]
    public async Task GetKey_WhenKeyHasNonSigUseOrServerReturnsError_SkipsNonSigAndSurvivesRefreshFailure()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("sig-1");
        System.Security.Cryptography.RSAParameters p = default;
        using (System.Security.Cryptography.RSA temp = System.Security.Cryptography.RSA.Create(2048))
        {
            p = temp.ExportParameters(includePrivateParameters: false);
        }

        string encN = System.Buffers.Text.Base64Url.EncodeToString(p.Modulus!);
        string encE = System.Buffers.Text.Base64Url.EncodeToString(p.Exponent!);
        string mixedJwks = $$"""
            {
              "keys": [
                {"kid":"enc-1","kty":"RSA","use":"enc","n":"{{encN}}","e":"{{encE}}"}
              ]
            }
            """;

        bool failServer = false;
        using FakeHttpMessageHandler handler = new((_, _) =>
            failServer
                ? FakeHttpMessageHandler.Json(HttpStatusCode.InternalServerError, "{}")
                : FakeHttpMessageHandler.Json(HttpStatusCode.OK, mixedJwks));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        using JwksCache cache = new(
            httpClient,
            new Uri("https://jwks.example.test/certs"),
            time,
            TimeSpan.FromHours(1),
            TimeSpan.FromMinutes(1));

        Assert.Null(await cache.GetKeyAsync("enc-1"));

        mixedJwks = signer.BuildJwksJson();
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.NotNull(await cache.GetKeyAsync("sig-1"));

        failServer = true;
        time.Advance(TimeSpan.FromHours(2));
        Assert.NotNull(await cache.GetKeyAsync("sig-1"));
        Assert.Null(await cache.GetKeyAsync("missing-kid"));
        Assert.Null(await cache.GetKeyAsync(""));
    }
}
