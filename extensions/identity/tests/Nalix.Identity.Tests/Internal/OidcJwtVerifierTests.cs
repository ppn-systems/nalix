// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Identity.Contracts;
using Nalix.Identity.Internal;
using Nalix.Identity.Tests.TestSupport;

namespace Nalix.Identity.Tests.Internal;

public sealed class OidcJwtVerifierTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Verify_WhenGoogleRs256TokenValid_ReturnsVerifiedEmail()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "client-123");
            w.WriteString("email", "Admin@Gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix - 10);
            w.WriteNumber("exp", nowUnix + 300);
        });

        OidcVerificationResult result = await verifier.VerifyAsync(jwt);

        Assert.True(result.IsSuccess);
        Assert.Equal("Admin@Gmail.com", result.VerifiedEmail);
    }

    [Fact]
    public async Task Verify_WhenEs256SignatureValid_ReturnsVerifiedEmail()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateEcP256("ec-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "accounts.google.com");
            w.WriteString("aud", "client-123");
            w.WriteString("email", "ops@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        OidcVerificationResult result = await verifier.VerifyAsync(jwt);

        Assert.True(result.IsSuccess);
        Assert.Equal("ops@gmail.com", result.VerifiedEmail);
    }

    [Fact]
    public async Task Verify_WhenPayloadTampered_ReturnsSignatureInvalid()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "client-123");
            w.WriteString("email", "user@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        string[] parts = jwt.Split('.');
        string forgedPayload = System.Buffers.Text.Base64Url.EncodeToString(
            System.Text.Encoding.UTF8.GetBytes(
                $$"""{"iss":"https://accounts.google.com","aud":"client-123","email":"hacker@gmail.com","email_verified":true,"iat":{{nowUnix}},"exp":{{nowUnix + 300}}}"""));
        string tampered = $"{parts[0]}.{forgedPayload}.{parts[2]}";

        OidcVerificationResult result = await verifier.VerifyAsync(tampered);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProtocolReason.SIGNATURE_INVALID, result.Reason);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("HS256")]
    public async Task Verify_WhenAlgorithmUnsupported_ReturnsCryptoUnsupported(string alg)
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "client-123");
            w.WriteString("email", "user@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        }, overrideAlg: alg);

        OidcVerificationResult result = await verifier.VerifyAsync(jwt);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProtocolReason.CRYPTO_UNSUPPORTED, result.Reason);
    }

    [Fact]
    public async Task Verify_WhenAudienceMismatches_ReturnsUnauthorized()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "evil-app-999");
            w.WriteString("email", "user@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        OidcVerificationResult result = await verifier.VerifyAsync(jwt);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, result.Reason);
    }

    [Fact]
    public async Task Verify_WhenTokenExpired_ReturnsTokenExpired()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "client-123");
            w.WriteString("email", "user@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix - 600);
            w.WriteNumber("exp", nowUnix - 120);
        });

        OidcVerificationResult result = await verifier.VerifyAsync(jwt);

        Assert.False(result.IsSuccess);
        Assert.Equal(ProtocolReason.TOKEN_EXPIRED, result.Reason);
    }

    [Fact]
    public async Task Verify_WhenMicrosoftXmsEdovFalseOrMissing_RejectsUnverifiedDomainClaim()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("ms-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/ms"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.MICROSOFT, cache, "ms-client", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string spoofedJwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0");
            w.WriteString("aud", "ms-client");
            w.WriteString("email", "victim@company.com");
            w.WriteBoolean("xms_edov", false);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        string verifiedJwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0");
            w.WriteString("aud", "ms-client");
            w.WriteString("email", "victim@company.com");
            w.WriteString("xms_edov", "true");
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        OidcVerificationResult spoofedResult = await verifier.VerifyAsync(spoofedJwt);
        OidcVerificationResult verifiedResult = await verifier.VerifyAsync(verifiedJwt);

        Assert.False(spoofedResult.IsSuccess);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, spoofedResult.Reason);
        Assert.True(verifiedResult.IsSuccess);
        Assert.Equal("victim@company.com", verifiedResult.VerifiedEmail);
    }

    [Fact]
    public async Task Verify_WhenAudienceIsArray_RequiresMatchingAzp()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string validMultiAud = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteStartArray("aud");
            w.WriteStringValue("other-client");
            w.WriteStringValue("client-123");
            w.WriteEndArray();
            w.WriteString("azp", "client-123");
            w.WriteString("email", "admin@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        string wrongAzp = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteStartArray("aud");
            w.WriteStringValue("other-client");
            w.WriteStringValue("client-123");
            w.WriteEndArray();
            w.WriteString("azp", "other-client");
            w.WriteString("email", "admin@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        OidcVerificationResult validResult = await verifier.VerifyAsync(validMultiAud);
        OidcVerificationResult rejectedResult = await verifier.VerifyAsync(wrongAzp);

        Assert.True(validResult.IsSuccess);
        Assert.Equal("admin@gmail.com", validResult.VerifiedEmail);
        Assert.False(rejectedResult.IsSuccess);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, rejectedResult.Reason);
    }

    [Fact]
    public async Task Verify_WhenAppleEs256TokenValid_ReturnsVerifiedEmail()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateEcP256("apple-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/apple"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.APPLE, cache, "com.example.nalix", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string jwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://appleid.apple.com");
            w.WriteString("aud", "com.example.nalix");
            w.WriteString("email", "appleuser@icloud.com");
            w.WriteString("email_verified", "true");
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        OidcVerificationResult result = await verifier.VerifyAsync(jwt);

        Assert.True(result.IsSuccess);
        Assert.Equal("appleuser@icloud.com", result.VerifiedEmail);
    }

    [Fact]
    public async Task Verify_WhenCustomOidcIssuerMatches_AcceptsTokenAndRejectsOtherIssuer()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("kc-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://sso.company.vn/certs"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(
            IdentityProvider.CUSTOM_OIDC,
            cache,
            "nalix-dashboard",
            null,
            time,
            TimeSpan.FromSeconds(60),
            TimeSpan.FromHours(1),
            expectedCustomIssuer: "https://sso.company.vn/realms/ops");

        long nowUnix = s_now.ToUnixTimeSeconds();
        string validJwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://sso.company.vn/realms/ops");
            w.WriteString("aud", "nalix-dashboard");
            w.WriteString("email", "sre@company.vn");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        string wrongIssuerJwt = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://evil.example.com/realms/ops");
            w.WriteString("aud", "nalix-dashboard");
            w.WriteString("email", "sre@company.vn");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        OidcVerificationResult validResult = await verifier.VerifyAsync(validJwt);
        OidcVerificationResult wrongResult = await verifier.VerifyAsync(wrongIssuerJwt);

        Assert.True(validResult.IsSuccess);
        Assert.Equal("sre@company.vn", validResult.VerifiedEmail);
        Assert.False(wrongResult.IsSuccess);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, wrongResult.Reason);
    }

    [Fact]
    public async Task Verify_WhenNotBeforeInFutureOrIatTooOldOrMalformed_ReturnsExpectedReasons()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("google-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/google"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(IdentityProvider.GOOGLE, cache, "client-123", null, time, TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string futureNbf = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "client-123");
            w.WriteString("email", "user@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("nbf", nowUnix + 600);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 1200);
        });

        string staleIat = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://accounts.google.com");
            w.WriteString("aud", "client-123");
            w.WriteString("email", "user@gmail.com");
            w.WriteBoolean("email_verified", true);
            w.WriteNumber("iat", nowUnix - 1200);
            w.WriteNumber("exp", nowUnix + 300);
        });

        Assert.Equal(ProtocolReason.UNAUTHORIZED, (await verifier.VerifyAsync(futureNbf)).Reason);
        Assert.Equal(ProtocolReason.TOKEN_EXPIRED, (await verifier.VerifyAsync(staleIat)).Reason);
        Assert.Equal(ProtocolReason.MALFORMED_PACKET, (await verifier.VerifyAsync("non-ascii-\u00E9.b.c")).Reason);
        Assert.Equal(ProtocolReason.MALFORMED_PACKET, (await verifier.VerifyAsync("a.b.c.d")).Reason);
        Assert.Equal(ProtocolReason.MALFORMED_PACKET, (await verifier.VerifyAsync("onlytwo.parts")).Reason);
    }

    [Fact]
    public async Task Verify_WhenMicrosoftTenantIdRestricted_EnforcesExactTenantGuid()
    {
        using JwtTestSigner signer = JwtTestSigner.CreateRsa("ms-1");
        using FakeHttpMessageHandler handler = new((_, _) => FakeHttpMessageHandler.Json(HttpStatusCode.OK, signer.BuildJwksJson()));
        using HttpClient httpClient = new(handler);
        ManualTimeProvider time = new(s_now);
        using JwksCache cache = new(httpClient, new Uri("https://jwks.example.test/ms"), time, TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        OidcJwtVerifier verifier = new(
            IdentityProvider.MICROSOFT,
            cache,
            "ms-client",
            "11111111-1111-1111-1111-111111111111",
            time,
            TimeSpan.FromSeconds(60),
            TimeSpan.FromHours(1));

        long nowUnix = s_now.ToUnixTimeSeconds();
        string matchingTenant = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0");
            w.WriteString("aud", "ms-client");
            w.WriteString("email", "ops@company.com");
            w.WriteBoolean("xms_edov", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        string otherTenant = signer.SignJwt(w =>
        {
            w.WriteString("iss", "https://login.microsoftonline.com/22222222-2222-2222-2222-222222222222/v2.0");
            w.WriteString("aud", "ms-client");
            w.WriteString("email", "ops@company.com");
            w.WriteBoolean("xms_edov", true);
            w.WriteNumber("iat", nowUnix);
            w.WriteNumber("exp", nowUnix + 300);
        });

        Assert.True((await verifier.VerifyAsync(matchingTenant)).IsSuccess);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, (await verifier.VerifyAsync(otherTenant)).Reason);
    }
}
