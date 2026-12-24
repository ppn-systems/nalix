// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Identity.Contracts;

namespace Nalix.Identity.Internal;

internal sealed class OidcJwtVerifier
{
    private readonly JwksCache _jwksCache;
    private readonly IdentityProvider _provider;
    private readonly string _expectedClientId;
    private readonly string? _expectedMicrosoftTenantId;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _clockSkew;
    private readonly TimeSpan _maxTokenAge;

    public OidcJwtVerifier(
        IdentityProvider provider,
        JwksCache jwksCache,
        string expectedClientId,
        string? expectedMicrosoftTenantId,
        TimeProvider timeProvider,
        TimeSpan clockSkew,
        TimeSpan maxTokenAge)
    {
        ArgumentNullException.ThrowIfNull(jwksCache);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedClientId);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _provider = provider;
        _jwksCache = jwksCache;
        _expectedClientId = expectedClientId.Trim();
        _expectedMicrosoftTenantId = string.IsNullOrWhiteSpace(expectedMicrosoftTenantId)
            ? null
            : expectedMicrosoftTenantId.Trim();
        _timeProvider = timeProvider;
        _clockSkew = clockSkew >= TimeSpan.Zero ? clockSkew : TimeSpan.Zero;
        _maxTokenAge = maxTokenAge > TimeSpan.Zero ? maxTokenAge : TimeSpan.FromHours(1);
    }

    public async ValueTask<OidcVerificationResult> VerifyAsync(string idToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idToken) || idToken.Length > IdentityAccess.MaxTokenLength)
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        if (!Ascii.IsValid(idToken))
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        ReadOnlySpan<char> tokenSpan = idToken.AsSpan();
        int firstDot = tokenSpan.IndexOf('.');
        if (firstDot <= 0)
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        int secondDotRel = tokenSpan[(firstDot + 1)..].IndexOf('.');
        if (secondDotRel <= 0)
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        int secondDot = firstDot + 1 + secondDotRel;
        if (secondDot >= idToken.Length - 1)
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        if (tokenSpan[(secondDot + 1)..].IndexOf('.') >= 0)
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        ReadOnlySpan<char> headerChars = idToken.AsSpan(0, firstDot);
        ReadOnlySpan<char> payloadChars = idToken.AsSpan(firstDot + 1, secondDot - firstDot - 1);
        ReadOnlySpan<char> signatureChars = idToken.AsSpan(secondDot + 1);

        if (!TRY_DECODE_BASE64_URL(headerChars, out byte[]? headerBytes) ||
            !TRY_DECODE_BASE64_URL(payloadChars, out byte[]? payloadBytes) ||
            !TRY_DECODE_BASE64_URL(signatureChars, out byte[]? signatureBytes))
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        if (!TRY_PARSE_HEADER(headerBytes!, out string? alg, out string? kid))
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        bool isRs256 = string.Equals(alg, "RS256", StringComparison.Ordinal);
        bool isEs256 = string.Equals(alg, "ES256", StringComparison.Ordinal);
        if (!isRs256 && !isEs256)
        {
            return OidcVerificationResult.Fail(ProtocolReason.CRYPTO_UNSUPPORTED);
        }

        if (!TRY_PARSE_CLAIMS(payloadBytes!, out JwtClaims claims))
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        // Verify cryptographic signature BEFORE checking claims/allowlist to avoid leaking policy state via timing.
        JwksKey? key = await _jwksCache.GetKeyAsync(kid!, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
        }

        if (isRs256 != key.IsRsa)
        {
            return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
        }

        byte[] signedBytes = Encoding.ASCII.GetBytes(idToken.AsSpan(0, secondDot).ToString());
        if (!VERIFY_SIGNATURE(key, isRs256, signedBytes, signatureBytes!))
        {
            return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
        }

        ProtocolReason claimFailure = this.VALIDATE_CLAIMS(claims);
        if (claimFailure != ProtocolReason.NONE)
        {
            return OidcVerificationResult.Fail(claimFailure);
        }

        return OidcVerificationResult.Success(claims.Email!);
    }

    private ProtocolReason VALIDATE_CLAIMS(JwtClaims claims)
    {
        if (!this.IS_VALID_ISSUER(claims.Issuer))
        {
            return ProtocolReason.UNAUTHORIZED;
        }

        if (!this.IS_VALID_AUDIENCE(claims))
        {
            return ProtocolReason.UNAUTHORIZED;
        }

        long nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        long skewSeconds = (long)_clockSkew.TotalSeconds;

        if (!claims.ExpirationUnix.HasValue)
        {
            return ProtocolReason.MALFORMED_PACKET;
        }

        if (nowUnix - skewSeconds >= claims.ExpirationUnix.Value)
        {
            return ProtocolReason.TOKEN_EXPIRED;
        }

        if (claims.NotBeforeUnix.HasValue && nowUnix + skewSeconds < claims.NotBeforeUnix.Value)
        {
            return ProtocolReason.UNAUTHORIZED;
        }

        if (!claims.IssuedAtUnix.HasValue)
        {
            return ProtocolReason.MALFORMED_PACKET;
        }

        long iat = claims.IssuedAtUnix.Value;
        if (iat > nowUnix + skewSeconds || nowUnix - iat > (long)_maxTokenAge.TotalSeconds + skewSeconds)
        {
            return ProtocolReason.TOKEN_EXPIRED;
        }

        if (string.IsNullOrWhiteSpace(claims.Email))
        {
            return ProtocolReason.UNAUTHORIZED;
        }

        if (_provider == IdentityProvider.GOOGLE)
        {
            if (claims.EmailVerified != true)
            {
                return ProtocolReason.UNAUTHORIZED;
            }
        }
        else if (_provider == IdentityProvider.MICROSOFT)
        {
            // Defend against Microsoft Entra cross-tenant nOAuth spoofing:
            // if xms_edov is present it MUST be true; if omitted, email_verified MUST be true.
            if (claims.XmsEdov.HasValue)
            {
                if (!claims.XmsEdov.Value)
                {
                    return ProtocolReason.UNAUTHORIZED;
                }
            }
            else if (claims.EmailVerified != true)
            {
                return ProtocolReason.UNAUTHORIZED;
            }
        }

        return ProtocolReason.NONE;
    }

    private bool IS_VALID_ISSUER(string? issuer)
    {
        if (string.IsNullOrEmpty(issuer))
        {
            return false;
        }

        if (_provider == IdentityProvider.GOOGLE)
        {
            return string.Equals(issuer, "https://accounts.google.com", StringComparison.Ordinal) ||
                   string.Equals(issuer, "accounts.google.com", StringComparison.Ordinal);
        }

        if (_provider == IdentityProvider.MICROSOFT)
        {
            const string Prefix = "https://login.microsoftonline.com/";
            const string Suffix = "/v2.0";

            if (!issuer.StartsWith(Prefix, StringComparison.Ordinal) ||
                !issuer.EndsWith(Suffix, StringComparison.Ordinal) ||
                issuer.Length <= Prefix.Length + Suffix.Length)
            {
                return false;
            }

            ReadOnlySpan<char> tenantSpan = issuer.AsSpan(Prefix.Length, issuer.Length - Prefix.Length - Suffix.Length);
            if (!Guid.TryParse(tenantSpan, out Guid tenantGuid) || tenantGuid == Guid.Empty)
            {
                return false;
            }

            if (_expectedMicrosoftTenantId is not null)
            {
                return Guid.TryParse(_expectedMicrosoftTenantId, out Guid expectedGuid) &&
                       expectedGuid == tenantGuid;
            }

            return true;
        }

        return false;
    }

    private bool IS_VALID_AUDIENCE(JwtClaims claims)
    {
        if (claims.Audiences is null || claims.Audiences.Count == 0)
        {
            return false;
        }

        bool matched = false;
        for (int i = 0; i < claims.Audiences.Count; i++)
        {
            if (string.Equals(claims.Audiences[i], _expectedClientId, StringComparison.Ordinal))
            {
                matched = true;
                break;
            }
        }

        if (!matched)
        {
            return false;
        }

        if (claims.Audiences.Count > 1)
        {
            return string.Equals(claims.AuthorizedParty, _expectedClientId, StringComparison.Ordinal);
        }

        return true;
    }

    private static bool VERIFY_SIGNATURE(
        JwksKey key,
        bool isRs256,
        ReadOnlySpan<byte> signedBytes,
        ReadOnlySpan<byte> signatureBytes)
    {
        try
        {
            if (isRs256)
            {
                using RSA rsa = RSA.Create();
                rsa.ImportParameters(key.ToRsaParameters());
                return rsa.VerifyData(signedBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }

            if (signatureBytes.Length != 64)
            {
                return false;
            }

            using ECDsa ecdsa = ECDsa.Create();
            ecdsa.ImportParameters(key.ToEcParameters());
            return ecdsa.VerifyData(
                signedBytes,
                signatureBytes,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool TRY_PARSE_HEADER(ReadOnlySpan<byte> headerBytes, out string? alg, out string? kid)
    {
        alg = null;
        kid = null;

        try
        {
            Utf8JsonReader reader = new(headerBytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("alg"u8))
                {
                    alg = READ_STRING_VALUE(ref reader);
                }
                else if (reader.ValueTextEquals("kid"u8))
                {
                    kid = READ_STRING_VALUE(ref reader);
                }
                else if (reader.Read())
                {
                    reader.Skip();
                }
            }

            return !string.IsNullOrEmpty(alg) && !string.IsNullOrEmpty(kid);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TRY_PARSE_CLAIMS(ReadOnlySpan<byte> payloadBytes, out JwtClaims claims)
    {
        claims = new JwtClaims();

        try
        {
            Utf8JsonReader reader = new(payloadBytes);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("iss"u8))
                {
                    claims.Issuer = READ_STRING_VALUE(ref reader);
                }
                else if (reader.ValueTextEquals("azp"u8))
                {
                    claims.AuthorizedParty = READ_STRING_VALUE(ref reader);
                }
                else if (reader.ValueTextEquals("email"u8))
                {
                    claims.Email = READ_STRING_VALUE(ref reader);
                }
                else if (reader.ValueTextEquals("email_verified"u8))
                {
                    claims.EmailVerified = READ_BOOL_CLAIM(ref reader);
                }
                else if (reader.ValueTextEquals("xms_edov"u8))
                {
                    claims.XmsEdov = READ_BOOL_CLAIM(ref reader);
                }
                else if (reader.ValueTextEquals("exp"u8))
                {
                    claims.ExpirationUnix = READ_INT64_CLAIM(ref reader);
                }
                else if (reader.ValueTextEquals("nbf"u8))
                {
                    claims.NotBeforeUnix = READ_INT64_CLAIM(ref reader);
                }
                else if (reader.ValueTextEquals("iat"u8))
                {
                    claims.IssuedAtUnix = READ_INT64_CLAIM(ref reader);
                }
                else if (reader.ValueTextEquals("aud"u8))
                {
                    claims.Audiences = READ_AUDIENCES(ref reader);
                }
                else if (reader.Read())
                {
                    reader.Skip();
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? READ_STRING_VALUE(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        reader.Skip();
        return null;
    }

    private static bool? READ_BOOL_CLAIM(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.True)
        {
            return true;
        }

        if (reader.TokenType == JsonTokenType.False)
        {
            return false;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? str = reader.GetString();
            if (string.Equals(str, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(str, "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        else
        {
            reader.Skip();
        }

        return null;
    }

    private static long? READ_INT64_CLAIM(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long val))
        {
            return val;
        }

        reader.Skip();
        return null;
    }

    private static List<string>? READ_AUDIENCES(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return null;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? single = reader.GetString();
            return string.IsNullOrEmpty(single) ? null : [single];
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            List<string> list = [];
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    string? item = reader.GetString();
                    if (!string.IsNullOrEmpty(item))
                    {
                        list.Add(item);
                    }
                }
                else
                {
                    reader.Skip();
                }
            }

            return list;
        }

        reader.Skip();
        return null;
    }

    private static bool TRY_DECODE_BASE64_URL(ReadOnlySpan<char> chars, out byte[]? bytes)
    {
        bytes = null;
        if (chars.IsEmpty)
        {
            return false;
        }

        try
        {
            bytes = Base64Url.DecodeFromChars(chars);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed class JwtClaims
    {
        public string? Issuer;
        public List<string>? Audiences;
        public string? AuthorizedParty;
        public string? Email;
        public bool? EmailVerified;
        public bool? XmsEdov;
        public long? ExpirationUnix;
        public long? NotBeforeUnix;
        public long? IssuedAtUnix;
    }
}

internal readonly struct OidcVerificationResult
{
    public ProtocolReason Reason { get; }

    public string? VerifiedEmail { get; }

    public bool IsSuccess => this.Reason == ProtocolReason.NONE && !string.IsNullOrEmpty(this.VerifiedEmail);

    private OidcVerificationResult(ProtocolReason reason, string? verifiedEmail)
    {
        this.Reason = reason;
        this.VerifiedEmail = verifiedEmail;
    }

    public static OidcVerificationResult Success(string verifiedEmail) => new(ProtocolReason.NONE, verifiedEmail);

    public static OidcVerificationResult Fail(ProtocolReason reason) => new(reason, null);
}
