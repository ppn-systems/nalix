// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Memory;
using Nalix.Identity.Contracts;

namespace Nalix.Identity.Internal;

internal sealed class OidcJwtVerifier
{
    private const int MaxKidChars = 128;
    private const int MaxSubjectChars = 256;

    private static ReadOnlySpan<byte> MsIssSuffix => "/v2.0"u8;
    private static ReadOnlySpan<byte> GoogleIssBare => "accounts.google.com"u8;
    private static ReadOnlySpan<byte> AppleIss => "https://appleid.apple.com"u8;
    private static ReadOnlySpan<byte> GoogleIssHttps => "https://accounts.google.com"u8;
    private static ReadOnlySpan<byte> MsIssPrefix => "https://login.microsoftonline.com/"u8;

    private readonly TimeSpan _clockSkew;
    private readonly JwksCache _jwksCache;
    private readonly TimeSpan _maxTokenAge;
    private readonly IdentityProvider _provider;
    private readonly bool _hasTenantRestriction;
    private readonly TimeProvider _timeProvider;
    private readonly byte[] _expectedClientIdUtf8;
    private readonly byte[]? _expectedCustomIssuerUtf8;
    private readonly Guid _expectedMicrosoftTenantGuid;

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

        string? kidForRefresh;
        string? emailForRefresh;
        string? subjectForRefresh;
        bool isRs256;

        using (BufferLease workspaceLease = BufferLease.Rent(totalWorkspace))
        {
            Span<byte> workspace = workspaceLease.SpanFull;
            Span<byte> signedBytes = workspace[..secondDot];
            if (Ascii.FromUtf16(tokenSpan[..secondDot], signedBytes, out _) != OperationStatus.Done)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            Span<byte> sigScratch = workspace.Slice(secondDot, sigMaxBytes);
            if (!Base64Url.TryDecodeFromChars(tokenSpan[(secondDot + 1)..], sigScratch, out int sigLen) || sigLen == 0)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            Span<byte> jsonScratch = workspace.Slice(secondDot + sigMaxBytes, jsonScratchSize);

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

            isRs256 = algKind == 1;

            if (!Base64Url.TryDecodeFromUtf8(signedBytes[(firstDot + 1)..], jsonScratch, out int payloadLen) || payloadLen == 0)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            Span<char> emailBuffer = stackalloc char[IdentityAccess.MaxUriOrEmailLength];
            Span<char> subjectBuffer = stackalloc char[MaxSubjectChars];
            if (!this.TRY_PARSE_CLAIMS(jsonScratch[..payloadLen], emailBuffer, subjectBuffer, out JwtClaims claims))
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET));
            }

            // Reject invalid/expired/wrong-audience claims in RAM before risking a cold JWKS HTTPS fetch.
            ProtocolReason claimFailure = this.VALIDATE_CLAIMS(claims, emailBuffer);
            if (claimFailure != ProtocolReason.NONE)
            {
                return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(claimFailure));
            }

            ReadOnlySpan<char> subjectSpan = subjectBuffer[..claims.SubjectLength];
            string verifiedSubject = subjectSpan.IsEmpty || subjectSpan.IsWhiteSpace()
                ? string.Empty
                : new string(subjectSpan);

            ReadOnlySpan<char> kidSpan = kidBuffer[..kidLen];
            if (!_jwksCache.TryGetCachedKey(kidSpan, out JwksKey? key, out bool shouldRefreshAsync))
            {
                if (!shouldRefreshAsync)
                {
                    return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID));
                }

                kidForRefresh = new string(kidSpan);
                emailForRefresh = new string(emailBuffer[..claims.EmailLength]);
                subjectForRefresh = verifiedSubject;
            }
            else
            {
                if (!VERIFY_SIGNATURE(key!, isRs256, signedBytes, sigScratch[..sigLen]))
                {
                    return new ValueTask<OidcVerificationResult>(OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID));
                }

                return new ValueTask<OidcVerificationResult>(
                    OidcVerificationResult.Success(new string(emailBuffer[..claims.EmailLength]), verifiedSubject));
            }
        }

        return this.VERIFY_AFTER_REFRESH_ASYNC(
            idToken,
            secondDot,
            kidForRefresh!,
            isRs256,
            emailForRefresh!,
            subjectForRefresh!,
            cancellationToken);
    }

    private async ValueTask<OidcVerificationResult> VERIFY_AFTER_REFRESH_ASYNC(
        string idToken,
        int secondDot,
        string kid,
        bool isRs256,
        string candidateEmail,
        string candidateSubject,
        CancellationToken cancellationToken)
    {
        JwksKey? refreshed = await _jwksCache.GetKeyAsync(kid, cancellationToken).ConfigureAwait(false);
        if (refreshed is null)
        {
            return OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
        }

        ReadOnlySpan<char> tokenSpan = idToken.AsSpan();
        int sigMaxBytes = Base64Url.GetMaxDecodedLength(idToken.Length - secondDot - 1);
        using BufferLease workspaceLease = BufferLease.Rent(secondDot + sigMaxBytes);
        Span<byte> workspace = workspaceLease.SpanFull;

        Span<byte> signedBytes = workspace[..secondDot];
        if (Ascii.FromUtf16(tokenSpan[..secondDot], signedBytes, out _) != OperationStatus.Done)
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        Span<byte> sigScratch = workspace.Slice(secondDot, sigMaxBytes);
        if (!Base64Url.TryDecodeFromChars(tokenSpan[(secondDot + 1)..], sigScratch, out int sigLen) || sigLen == 0)
        {
            return OidcVerificationResult.Fail(ProtocolReason.MALFORMED_PACKET);
        }

        return VERIFY_SIGNATURE(refreshed, isRs256, signedBytes, sigScratch[..sigLen])
            ? OidcVerificationResult.Success(candidateEmail, candidateSubject)
            : OidcVerificationResult.Fail(ProtocolReason.SIGNATURE_INVALID);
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
            return issuerUtf8.SequenceEqual(GoogleIssHttps) || issuerUtf8.SequenceEqual(GoogleIssBare);
        }

        if (_provider == IdentityProvider.APPLE)
        {
            return issuerUtf8.SequenceEqual(AppleIss);
        }

        if (_provider == IdentityProvider.CUSTOM_OIDC)
        {
            return _expectedCustomIssuerUtf8 is not null && issuerUtf8.SequenceEqual(_expectedCustomIssuerUtf8);
        }

        if (_provider == IdentityProvider.MICROSOFT)
        {
            if (issuerUtf8.Length <= MsIssPrefix.Length + MsIssSuffix.Length ||
                !issuerUtf8.StartsWith(MsIssPrefix) ||
                !issuerUtf8.EndsWith(MsIssSuffix))
            {
                return false;
            }

            ReadOnlySpan<byte> tenantSpan = issuerUtf8[MsIssPrefix.Length..^MsIssSuffix.Length];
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
        if (isRs256 != key.IsRsa)
        {
            return false;
        }

        Span<byte> hash = stackalloc byte[32];
        _ = SHA256.HashData(signedBytes, hash);
        return key.VerifyHash(hash, signatureBytes);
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
        Span<char> subjectBuffer,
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
                else if (reader.ValueTextEquals("sub"u8))
                {
                    if (reader.Read() &&
                        reader.TokenType == JsonTokenType.String &&
                        !reader.HasValueSequence &&
                        reader.ValueSpan.Length > 0 &&
                        reader.ValueSpan.Length <= subjectBuffer.Length)
                    {
                        claims.SubjectLength = reader.CopyString(subjectBuffer);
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
        public int SubjectLength;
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

    public string Subject { get; }

    public bool IsSuccess => this.Reason == ProtocolReason.NONE && !string.IsNullOrEmpty(this.VerifiedEmail);

    private OidcVerificationResult(ProtocolReason reason, string? verifiedEmail, string subject)
    {
        this.Reason = reason;
        this.VerifiedEmail = verifiedEmail;
        this.Subject = subject;
    }

    public static OidcVerificationResult Success(string verifiedEmail, string subject = "")
        => new(ProtocolReason.NONE, verifiedEmail, subject);

    public static OidcVerificationResult Fail(ProtocolReason reason) => new(reason, null, string.Empty);
}
