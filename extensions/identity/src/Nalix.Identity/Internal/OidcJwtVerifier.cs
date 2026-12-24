// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Identity.Contracts;

namespace Nalix.Identity.Internal;

internal sealed class OidcJwtVerifier
{
    private const int MaxKidChars = 128;

    private static readonly byte[] s_googleIssHttps = "https://accounts.google.com"u8.ToArray();
    private static readonly byte[] s_googleIssBare = "accounts.google.com"u8.ToArray();
    private static readonly byte[] s_appleIss = "https://appleid.apple.com"u8.ToArray();
    private static readonly byte[] s_msIssPrefix = "https://login.microsoftonline.com/"u8.ToArray();
    private static readonly byte[] s_msIssSuffix = "/v2.0"u8.ToArray();

    private readonly JwksCache _jwksCache;
    private readonly IdentityProvider _provider;
    private readonly byte[] _expectedClientIdUtf8;
    private readonly byte[]? _expectedCustomIssuerUtf8;
    private readonly bool _hasTenantRestriction;
    private readonly Guid _expectedMicrosoftTenantGuid;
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
        TimeSpan maxTokenAge,
        string? expectedCustomIssuer = null)
    {
        ArgumentNullException.ThrowIfNull(jwksCache);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedClientId);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _provider = provider;
        _jwksCache = jwksCache;
        _expectedClientIdUtf8 = Encoding.UTF8.GetBytes(expectedClientId.Trim());

        if (provider == IdentityProvider.CUSTOM_OIDC)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(expectedCustomIssuer);
            _expectedCustomIssuerUtf8 = Encoding.UTF8.GetBytes(expectedCustomIssuer.Trim());
        }

        if (!string.IsNullOrWhiteSpace(expectedMicrosoftTenantId))
        {
            _hasTenantRestriction = true;
            _expectedMicrosoftTenantGuid = Guid.TryParse(expectedMicrosoftTenantId.Trim(), out Guid parsed)
                ? parsed
                : Guid.Empty;
        }

        _timeProvider = timeProvider;
        _clockSkew = clockSkew >= TimeSpan.Zero ? clockSkew : TimeSpan.Zero;
        _maxTokenAge = maxTokenAge > TimeSpan.Zero ? maxTokenAge : TimeSpan.FromHours(1);
    }

    public ValueTask<OidcVerificationResult> VerifyAsync(string idToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idToken) || idToken.Length > IdentityAccess.MaxTokenLength)
        {
            return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
        }

        if (!Ascii.IsValid(idToken))
        {
            return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
        }

        ReadOnlySpan<char> tokenSpan = idToken.AsSpan();
        int firstDot = tokenSpan.IndexOf('.');
        if (firstDot <= 0)
        {
            return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
        }

        int secondDotRel = tokenSpan[(firstDot + 1)..].IndexOf('.');
        if (secondDotRel <= 0)
        {
            return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
        }

        int secondDot = firstDot + 1 + secondDotRel;
        if (secondDot >= idToken.Length - 1)
        {
            return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
        }

        if (tokenSpan[(secondDot + 1)..].IndexOf('.') >= 0)
        {
            return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
        }

        int headerMaxBytes = Base64Url.GetMaxDecodedLength(firstDot);
        int payloadMaxBytes = Base64Url.GetMaxDecodedLength(secondDot - firstDot - 1);
        int sigMaxBytes = Base64Url.GetMaxDecodedLength(idToken.Length - secondDot - 1);
        int jsonScratchSize = Math.Max(headerMaxBytes, payloadMaxBytes);
        int totalWorkspace = secondDot + sigMaxBytes + jsonScratchSize;

        byte[] workspace = ArrayPool<byte>.Shared.Rent(totalWorkspace);
        string? kidForRefresh = null;

        try
        {
            Span<byte> signedBytes = workspace.AsSpan(0, secondDot);
            if (Ascii.FromUtf16(tokenSpan[..secondDot], signedBytes, out _) != OperationStatus.Done)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            Span<byte> sigScratch = workspace.AsSpan(secondDot, sigMaxBytes);
            if (!Base64Url.TryDecodeFromChars(tokenSpan[(secondDot + 1)..], sigScratch, out int sigLen) || sigLen == 0)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            Span<byte> jsonScratch = workspace.AsSpan(secondDot + sigMaxBytes, jsonScratchSize);

            if (!Base64Url.TryDecodeFromUtf8(signedBytes[..firstDot], jsonScratch, out int headerLen) || headerLen == 0)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            Span<char> kidBuffer = stackalloc char[MaxKidChars];
            if (!TRY_PARSE_HEADER(jsonScratch[..headerLen], kidBuffer, out int algKind, out int kidLen))
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            if (algKind == 0)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.CRYPTO_UNSUPPORTED));
            }

            if (!Base64Url.TryDecodeFromUtf8(signedBytes[(firstDot + 1)..], jsonScratch, out int payloadLen) || payloadLen == 0)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            Span<char> emailBuffer = stackalloc char[IdentityAccess.MaxUriOrEmailLength];
            if (!this.TRY_PARSE_CLAIMS(jsonScratch[..payloadLen], emailBuffer, out JwtClaims claims))
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            ReadOnlySpan<char> kidSpan = kidBuffer[..kidLen];
            if (!_jwksCache.TryGetCachedKey(kidSpan, out JwksKey? key, out bool shouldRefreshAsync))
            {
                if (!shouldRefreshAsync)
                {
                    return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID));
                }

                kidForRefresh = new string(kidSpan);
            }
            else
            {
                OidcVerificationResult result = this.VERIFY_WITH_KEY(
                    key!,
                    algKind == 1,
                    signedBytes,
                    sigScratch[..sigLen],
                    claims,
                    emailBuffer);
                return new ValueTask<OidcVerificationResult>(result);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workspace);
        }

        return this.VERIFY_AFTER_REFRESH_ASYNC(idToken, kidForRefresh!, cancellationToken);
    }

    private async ValueTask<OidcVerificationResult> VERIFY_AFTER_REFRESH_ASYNC(
        string idToken,
        string kid,
        CancellationToken cancellationToken)
    {
        JwksKey? refreshed = await _jwksCache.GetKeyAsync(kid, cancellationToken).ConfigureAwait(false);
        if (refreshed is null)
        {
            return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
        }

        return this.VERIFY_SYNCHRONOUS_ONLY(idToken);
    }

    private OidcVerificationResult VERIFY_SYNCHRONOUS_ONLY(string idToken)
    {
        ReadOnlySpan<char> tokenSpan = idToken.AsSpan();
        int firstDot = tokenSpan.IndexOf('.');
        int secondDot = firstDot + 1 + tokenSpan[(firstDot + 1)..].IndexOf('.');

        int headerMaxBytes = Base64Url.GetMaxDecodedLength(firstDot);
        int payloadMaxBytes = Base64Url.GetMaxDecodedLength(secondDot - firstDot - 1);
        int sigMaxBytes = Base64Url.GetMaxDecodedLength(idToken.Length - secondDot - 1);
        int jsonScratchSize = Math.Max(headerMaxBytes, payloadMaxBytes);
        byte[] workspace = ArrayPool<byte>.Shared.Rent(secondDot + sigMaxBytes + jsonScratchSize);

        try
        {
            Span<byte> signedBytes = workspace.AsSpan(0, secondDot);
            if (Ascii.FromUtf16(tokenSpan[..secondDot], signedBytes, out _) != OperationStatus.Done)
            {
                return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
            }

            Span<byte> sigScratch = workspace.AsSpan(secondDot, sigMaxBytes);
            if (!Base64Url.TryDecodeFromChars(tokenSpan[(secondDot + 1)..], sigScratch, out int sigLen) || sigLen == 0)
            {
                return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
            }

            Span<byte> jsonScratch = workspace.AsSpan(secondDot + sigMaxBytes, jsonScratchSize);
            if (!Base64Url.TryDecodeFromUtf8(signedBytes[..firstDot], jsonScratch, out int headerLen) || headerLen == 0)
            {
                return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
            }

            Span<char> kidBuffer = stackalloc char[MaxKidChars];
            if (!TRY_PARSE_HEADER(jsonScratch[..headerLen], kidBuffer, out int algKind, out int kidLen))
            {
                return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
            }

            if (algKind == 0)
            {
                return OidcVerificationResult.Fail(ProtocolReason.CRYPTO_UNSUPPORTED);
            }

            if (!Base64Url.TryDecodeFromUtf8(signedBytes[(firstDot + 1)..], jsonScratch, out int payloadLen) || payloadLen == 0)
            {
                return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
            }

            Span<char> emailBuffer = stackalloc char[IdentityAccess.MaxUriOrEmailLength];
            if (!this.TRY_PARSE_CLAIMS(jsonScratch[..payloadLen], emailBuffer, out JwtClaims claims))
            {
                return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
            }

            if (!_jwksCache.TryGetCachedKey(kidBuffer[..kidLen], out JwksKey? key, out _) || key is null)
            {
                return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
            }

            return this.VERIFY_WITH_KEY(
                key,
                algKind == 1,
                signedBytes,
                sigScratch[..sigLen],
                claims,
                emailBuffer);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(workspace);
        }
    }

    private OidcVerificationResult VERIFY_WITH_KEY(
        JwksKey key,
        bool isRs256,
        ReadOnlySpan<byte> signedBytes,
        ReadOnlySpan<byte> signatureBytes,
        JwtClaims claims,
        ReadOnlySpan<char> emailBuffer)
    {
        if (isRs256 != key.IsRsa || signatureBytes.Length != key.ExpectedSignatureBytes)
        {
            return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
        }

        if (!VERIFY_SIGNATURE(key, isRs256, signedBytes, signatureBytes))
        {
            return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
        }

        ProtocolReason claimFailure = this.VALIDATE_CLAIMS(claims, emailBuffer);
        if (claimFailure != ProtocolReason.NONE)
        {
            return OidcVerificationResult.Fail(claimFailure);
        }

        return OidcVerificationResult.Success(new string(emailBuffer[..claims.EmailLength]));
    }

    private ProtocolReason VALIDATE_CLAIMS(JwtClaims claims, ReadOnlySpan<char> emailBuffer)
    {
        if (!claims.IssuerValid || !IS_VALID_AUDIENCE(claims))
        {
            return ProtocolReason.UNAUTHORIZED;
        }

        long nowUnix = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        long skewSeconds = (long)_clockSkew.TotalSeconds;

        if (!claims.HasExpiration)
        {
            return ProtocolReason.MALFORMED_PACKET;
        }

        if (nowUnix - skewSeconds >= claims.ExpirationUnix)
        {
            return ProtocolReason.TOKEN_EXPIRED;
        }

        if (claims.HasNotBefore && nowUnix + skewSeconds < claims.NotBeforeUnix)
        {
            return ProtocolReason.UNAUTHORIZED;
        }

        if (!claims.HasIssuedAt)
        {
            return ProtocolReason.MALFORMED_PACKET;
        }

        long iat = claims.IssuedAtUnix;
        if (iat > nowUnix + skewSeconds || nowUnix - iat > (long)_maxTokenAge.TotalSeconds + skewSeconds)
        {
            return ProtocolReason.TOKEN_EXPIRED;
        }

        if (claims.EmailLength <= 0 || emailBuffer[..claims.EmailLength].IsWhiteSpace())
        {
            return ProtocolReason.UNAUTHORIZED;
        }

        if (_provider is IdentityProvider.GOOGLE or IdentityProvider.APPLE or IdentityProvider.CUSTOM_OIDC)
        {
            if (claims.EmailVerifiedState != 1)
            {
                return ProtocolReason.UNAUTHORIZED;
            }
        }
        else if (_provider == IdentityProvider.MICROSOFT)
        {
            // Defend against Microsoft Entra cross-tenant nOAuth spoofing:
            // if xms_edov is present it MUST be true; if omitted, email_verified MUST be true.
            if (claims.XmsEdovState != 0)
            {
                if (claims.XmsEdovState != 1)
                {
                    return ProtocolReason.UNAUTHORIZED;
                }
            }
            else if (claims.EmailVerifiedState != 1)
            {
                return ProtocolReason.UNAUTHORIZED;
            }
        }

        return ProtocolReason.NONE;
    }

    private static bool IS_VALID_AUDIENCE(JwtClaims claims)
    {
        if (claims.AudienceCount == 0 || !claims.AudienceMatched)
        {
            return false;
        }

        return claims.AudienceCount == 1 || claims.AzpMatched;
    }

    private bool IS_VALID_ISSUER_UTF8(ReadOnlySpan<byte> issuerUtf8)
    {
        if (issuerUtf8.IsEmpty)
        {
            return false;
        }

        if (_provider == IdentityProvider.GOOGLE)
        {
            return issuerUtf8.SequenceEqual(s_googleIssHttps) || issuerUtf8.SequenceEqual(s_googleIssBare);
        }

        if (_provider == IdentityProvider.APPLE)
        {
            return issuerUtf8.SequenceEqual(s_appleIss);
        }

        if (_provider == IdentityProvider.CUSTOM_OIDC)
        {
            return _expectedCustomIssuerUtf8 is not null && issuerUtf8.SequenceEqual(_expectedCustomIssuerUtf8);
        }

        if (_provider == IdentityProvider.MICROSOFT)
        {
            if (issuerUtf8.Length <= s_msIssPrefix.Length + s_msIssSuffix.Length ||
                !issuerUtf8.StartsWith(s_msIssPrefix) ||
                !issuerUtf8.EndsWith(s_msIssSuffix))
            {
                return false;
            }

            ReadOnlySpan<byte> tenantSpan = issuerUtf8[s_msIssPrefix.Length..^s_msIssSuffix.Length];
            if (!Utf8Parser.TryParse(tenantSpan, out Guid tenantGuid, out int consumed, 'D') ||
                consumed != tenantSpan.Length ||
                tenantGuid == Guid.Empty)
            {
                return false;
            }

            return !_hasTenantRestriction || (_expectedMicrosoftTenantGuid != Guid.Empty && tenantGuid == _expectedMicrosoftTenantGuid);
        }

        return false;
    }

    private static bool VERIFY_SIGNATURE(
        JwksKey key,
        bool isRs256,
        ReadOnlySpan<byte> signedBytes,
        ReadOnlySpan<byte> signatureBytes)
    {
        try
        {
            Span<byte> hash = stackalloc byte[32];
            _ = SHA256.HashData(signedBytes, hash);

            if (isRs256)
            {
                using RSA rsa = RSA.Create();
                rsa.ImportParameters(key.ToRsaParameters());
                return rsa.VerifyHash(hash, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }

            using ECDsa ecdsa = ECDsa.Create();
            ecdsa.ImportParameters(key.ToEcParameters());
            return ecdsa.VerifyHash(hash, signatureBytes, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool TRY_PARSE_HEADER(
        ReadOnlySpan<byte> headerBytes,
        Span<char> kidBuffer,
        out int algKind,
        out int kidLen)
    {
        algKind = 0;
        kidLen = 0;
        bool hasAlg = false;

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
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        hasAlg = reader.ValueSpan.Length > 0;
                        if (reader.ValueTextEquals("RS256"u8))
                        {
                            algKind = 1;
                        }
                        else if (reader.ValueTextEquals("ES256"u8))
                        {
                            algKind = 2;
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("kid"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.String &&
                        !reader.HasValueSequence &&
                        reader.ValueSpan.Length is > 0 and <= MaxKidChars)
                    {
                        kidLen = reader.CopyString(kidBuffer);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.Read())
                {
                    reader.Skip();
                }
            }

            return hasAlg && kidLen > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool TRY_PARSE_CLAIMS(
        ReadOnlySpan<byte> payloadBytes,
        Span<char> emailBuffer,
        out JwtClaims claims)
    {
        claims = default;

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
                    if (reader.Read() && reader.TokenType == JsonTokenType.String)
                    {
                        claims.IssuerValid = !reader.HasValueSequence && this.IS_VALID_ISSUER_UTF8(reader.ValueSpan);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("azp"u8))
                {
                    if (reader.Read() && reader.TokenType == JsonTokenType.String)
                    {
                        claims.AzpMatched = reader.ValueTextEquals(_expectedClientIdUtf8);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("email"u8))
                {
                    if (reader.Read() &&
                        reader.TokenType == JsonTokenType.String &&
                        !reader.HasValueSequence &&
                        reader.ValueSpan.Length > 0 &&
                        reader.ValueSpan.Length <= emailBuffer.Length)
                    {
                        claims.EmailLength = reader.CopyString(emailBuffer);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("email_verified"u8))
                {
                    claims.EmailVerifiedState = READ_TRISTATE_BOOL_CLAIM(ref reader);
                }
                else if (reader.ValueTextEquals("xms_edov"u8))
                {
                    claims.XmsEdovState = READ_TRISTATE_BOOL_CLAIM(ref reader);
                }
                else if (reader.ValueTextEquals("exp"u8))
                {
                    claims.HasExpiration = TRY_READ_INT64_CLAIM(ref reader, out claims.ExpirationUnix);
                }
                else if (reader.ValueTextEquals("nbf"u8))
                {
                    claims.HasNotBefore = TRY_READ_INT64_CLAIM(ref reader, out claims.NotBeforeUnix);
                }
                else if (reader.ValueTextEquals("iat"u8))
                {
                    claims.HasIssuedAt = TRY_READ_INT64_CLAIM(ref reader, out claims.IssuedAtUnix);
                }
                else if (reader.ValueTextEquals("aud"u8))
                {
                    this.READ_AUDIENCES(ref reader, ref claims);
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

    private static byte READ_TRISTATE_BOOL_CLAIM(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return 0;
        }

        if (reader.TokenType == JsonTokenType.True)
        {
            return 1;
        }

        if (reader.TokenType == JsonTokenType.False)
        {
            return 2;
        }

        if (reader.TokenType == JsonTokenType.String && !reader.HasValueSequence)
        {
            if (reader.ValueTextEquals("true"u8) || reader.ValueTextEquals("True"u8) || reader.ValueTextEquals("TRUE"u8))
            {
                return 1;
            }

            if (reader.ValueTextEquals("false"u8) || reader.ValueTextEquals("False"u8) || reader.ValueTextEquals("FALSE"u8))
            {
                return 2;
            }
        }
        else
        {
            reader.Skip();
        }

        return 0;
    }

    private static bool TRY_READ_INT64_CLAIM(ref Utf8JsonReader reader, out long value)
    {
        value = 0;
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out value))
        {
            return true;
        }

        reader.Skip();
        return false;
    }

    private void READ_AUDIENCES(ref Utf8JsonReader reader, ref JwtClaims claims)
    {
        if (!reader.Read())
        {
            return;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            if (!reader.ValueSpan.IsEmpty)
            {
                claims.AudienceCount = 1;
                claims.AudienceMatched = reader.ValueTextEquals(_expectedClientIdUtf8);
            }

            return;
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    if (!reader.ValueSpan.IsEmpty)
                    {
                        claims.AudienceCount++;
                        if (!claims.AudienceMatched && reader.ValueTextEquals(_expectedClientIdUtf8))
                        {
                            claims.AudienceMatched = true;
                        }
                    }
                }
                else
                {
                    reader.Skip();
                }
            }

            return;
        }

        reader.Skip();
    }

    private struct JwtClaims
    {
        public bool IssuerValid;
        public int AudienceCount;
        public bool AudienceMatched;
        public bool AzpMatched;
        public int EmailLength;
        public byte EmailVerifiedState;
        public byte XmsEdovState;
        public bool HasExpiration;
        public long ExpirationUnix;
        public bool HasNotBefore;
        public long NotBeforeUnix;
        public bool HasIssuedAt;
        public long IssuedAtUnix;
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
