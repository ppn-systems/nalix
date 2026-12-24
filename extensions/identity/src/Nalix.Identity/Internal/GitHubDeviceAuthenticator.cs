// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Net.Http.Headers;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Environment.Memory;
using Nalix.Identity.Contracts;

namespace Nalix.Identity.Internal;

internal sealed class GitHubDeviceAuthenticator
{
    #region Constants and Fields

    private const int MaxStartsPerConnection = 5;
    private const int MaxGitHubResponseBytes = 64 * 1024;
    private static readonly Uri s_deviceCodeUri = new("https://github.com/login/device/code", UriKind.Absolute);
    private static readonly Uri s_accessTokenUri = new("https://github.com/login/oauth/access_token", UriKind.Absolute);
    private static readonly Uri s_userEmailsUri = new("https://api.github.com/user/emails", UriKind.Absolute);

    private static readonly MediaTypeHeaderValue s_jsonMediaType = new("application/json");
    private static readonly ProductInfoHeaderValue s_userAgent = new("Nalix-Identity", "1.0");
    private static readonly MediaTypeWithQualityHeaderValue s_acceptJson = new("application/json");
    private static readonly MediaTypeWithQualityHeaderValue s_acceptGitHub = new("application/vnd.github+json");
    private static readonly AttributeKey s_deviceSessionKey = AttributeKey.FromName("Nalix.Identity.GitHubDevice");

    private readonly string _clientId;
    private readonly AccessPolicy _policy;
    private readonly HttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _deviceFlowTimeout;
    private readonly byte[] _deviceCodeRequestUtf8;

    #endregion Constants and Fields

    #region Constructors

    public GitHubDeviceAuthenticator(
        HttpClient httpClient,
        string clientId,
        TimeProvider timeProvider,
        TimeSpan deviceFlowTimeout,
        AccessPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(policy);

        _httpClient = httpClient;
        _clientId = clientId.Trim();
        _deviceCodeRequestUtf8 = BUILD_DEVICE_CODE_REQUEST(_clientId);
        _timeProvider = timeProvider;
        _deviceFlowTimeout = deviceFlowTimeout > TimeSpan.Zero ? deviceFlowTimeout : TimeSpan.FromMinutes(5);
        _policy = policy;
    }

    #endregion Constructors

    #region API

    public ValueTask<GitHubStartResult> StartAsync(
        IConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        GitHubDeviceSession session = GET_OR_CREATE_SESSION(connection);
        lock (session.Gate)
        {
            if (session.StartCount >= MaxStartsPerConnection)
            {
                return new ValueTask<GitHubStartResult>(GitHubStartResult.Fail(ProtocolReason.RATE_LIMITED));
            }

            session.StartCount++;
            session.ClearPending();
        }

        return this.START_HTTP_ASYNC(session, cancellationToken);
    }

    #endregion API

    private async ValueTask<GitHubStartResult> START_HTTP_ASYNC(
        GitHubDeviceSession session,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, s_deviceCodeUri);
        request.Headers.Accept.Add(s_acceptJson);
        ByteArrayContent bodyContent = new(_deviceCodeRequestUtf8);
        bodyContent.Headers.ContentType = s_jsonMediaType;
        request.Content = bodyContent;

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return GitHubStartResult.Fail(ProtocolReason.DEPENDENCY_FAILURE);
        }

        using BufferLease? payload = await HttpPayloadBuffer.ReadBoundedAsync(
            response.Content,
            MaxGitHubResponseBytes,
            zeroOnDispose: true,
            cancellationToken).ConfigureAwait(false);
        if (payload is null || !TRY_PARSE_DEVICE_CODE_RESPONSE(
                payload.Span,
                out string? deviceCode,
                out string? userCode,
                out string? verificationUri,
                out int expiresIn,
                out int interval))
        {
            return GitHubStartResult.Fail(ProtocolReason.DEPENDENCY_FAILURE);
        }

        int boundedInterval = Math.Clamp(interval > 0 ? interval : 5, 1, ushort.MaxValue);
        int maxTimeoutSeconds = (int)Math.Min(_deviceFlowTimeout.TotalSeconds, ushort.MaxValue);
        int boundedExpires = Math.Clamp(Math.Min(expiresIn > 0 ? expiresIn : maxTimeoutSeconds, maxTimeoutSeconds), 1, ushort.MaxValue);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (session.Gate)
        {
            session.DeviceCode = deviceCode;
            session.IntervalSeconds = (ushort)boundedInterval;
            session.ExpiresAtUtc = now.AddSeconds(boundedExpires);
            session.NextPollAllowedUtc = now.AddSeconds(boundedInterval);
        }

        return GitHubStartResult.Challenge(userCode!, verificationUri!, (ushort)boundedInterval, (ushort)boundedExpires);
    }

    public ValueTask<GitHubPollResult> PollAsync(
        IConnection connection,
        bool allowUnboundVerifiedEmail = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        GitHubDeviceSession? session = GET_SESSION(connection);
        if (session is null)
        {
            return new ValueTask<GitHubPollResult>(GitHubPollResult.Fail(ProtocolReason.STATE_VIOLATION, countAsFailure: false));
        }

        string? deviceCode;
        ushort intervalSeconds;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (session.Gate)
        {
            if (string.IsNullOrEmpty(session.DeviceCode))
            {
                return new ValueTask<GitHubPollResult>(GitHubPollResult.Fail(ProtocolReason.STATE_VIOLATION, countAsFailure: false));
            }

            if (now >= session.ExpiresAtUtc)
            {
                session.ClearPending();
                return new ValueTask<GitHubPollResult>(GitHubPollResult.Fail(ProtocolReason.TOKEN_EXPIRED, countAsFailure: true));
            }

            if (now < session.NextPollAllowedUtc)
            {
                return new ValueTask<GitHubPollResult>(GitHubPollResult.Pending(session.IntervalSeconds));
            }

            deviceCode = session.DeviceCode;
            intervalSeconds = session.IntervalSeconds;
            session.NextPollAllowedUtc = now.AddSeconds(intervalSeconds);
        }

        return this.POLL_HTTP_ASYNC(connection, session, deviceCode, intervalSeconds, allowUnboundVerifiedEmail, cancellationToken);
    }

    private async ValueTask<GitHubPollResult> POLL_HTTP_ASYNC(
        IConnection connection,
        GitHubDeviceSession session,
        string deviceCode,
        ushort intervalSeconds,
        bool allowUnboundVerifiedEmail,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage tokenResponse;
        byte[] pollBuffer = BufferLease.ByteArrayPool.Rent(256 + ((_clientId.Length + deviceCode.Length) * 3));
        using (BufferLease pollLease = BufferLease.FromRented(pollBuffer, 0, zeroOnDispose: true))
        {
            int pollLen = WRITE_ACCESS_TOKEN_REQUEST(_clientId, deviceCode, pollBuffer);
            pollLease.CommitLength(pollLen);

            using HttpRequestMessage tokenRequest = new(HttpMethod.Post, s_accessTokenUri);
            tokenRequest.Headers.Accept.Add(s_acceptJson);
            ReadOnlyMemoryContent tokenContent = new(pollLease.Memory);
            tokenContent.Headers.ContentType = s_jsonMediaType;
            tokenRequest.Content = tokenContent;

            tokenResponse = await _httpClient.SendAsync(
                tokenRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }

        string? accessToken;
        using (tokenResponse)
        {
            if (!tokenResponse.IsSuccessStatusCode)
            {
                return GitHubPollResult.Fail(ProtocolReason.DEPENDENCY_FAILURE, countAsFailure: false);
            }

            using BufferLease? tokenPayload = await HttpPayloadBuffer.ReadBoundedAsync(
                tokenResponse.Content,
                MaxGitHubResponseBytes,
                zeroOnDispose: true,
                cancellationToken).ConfigureAwait(false);
            if (tokenPayload is null || !TRY_PARSE_TOKEN_RESPONSE(tokenPayload.Span, out accessToken, out int errorKind))
            {
                return GitHubPollResult.Fail(ProtocolReason.DEPENDENCY_FAILURE, countAsFailure: false);
            }

            if (string.IsNullOrEmpty(accessToken))
            {
                if (errorKind == 1)
                {
                    return GitHubPollResult.Pending(intervalSeconds);
                }

                if (errorKind == 2)
                {
                    DateTimeOffset current = _timeProvider.GetUtcNow();
                    ushort updatedInterval;
                    lock (session.Gate)
                    {
                        int bumped = Math.Min(session.IntervalSeconds + 5, ushort.MaxValue);
                        updatedInterval = (ushort)bumped;
                        session.IntervalSeconds = updatedInterval;
                        session.NextPollAllowedUtc = current.AddSeconds(updatedInterval);
                    }

                    return GitHubPollResult.Pending(updatedInterval);
                }

                if (errorKind == 3)
                {
                    lock (session.Gate)
                    {
                        session.ClearPending();
                    }

                    return GitHubPollResult.Fail(ProtocolReason.TOKEN_EXPIRED, countAsFailure: true);
                }

                if (errorKind == 4)
                {
                    lock (session.Gate)
                    {
                        session.ClearPending();
                    }

                    return GitHubPollResult.Fail(ProtocolReason.UNAUTHORIZED, countAsFailure: true);
                }

                return GitHubPollResult.Fail(ProtocolReason.UNAUTHORIZED, countAsFailure: true);
            }
        }

        // Device code is single-use once exchanged for an access token.
        lock (session.Gate)
        {
            session.ClearPending();
        }

        using HttpRequestMessage emailsRequest = new(HttpMethod.Get, s_userEmailsUri);
        emailsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        emailsRequest.Headers.Accept.Add(s_acceptGitHub);
        emailsRequest.Headers.UserAgent.Add(s_userAgent);

        using HttpResponseMessage emailsResponse = await _httpClient.SendAsync(
            emailsRequest,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!emailsResponse.IsSuccessStatusCode)
        {
            return GitHubPollResult.Fail(ProtocolReason.DEPENDENCY_FAILURE, countAsFailure: false);
        }

        using BufferLease? emailsPayload = await HttpPayloadBuffer.ReadBoundedAsync(
            emailsResponse.Content,
            MaxGitHubResponseBytes,
            zeroOnDispose: true,
            cancellationToken).ConfigureAwait(false);
        if (emailsPayload is null)
        {
            return GitHubPollResult.Fail(ProtocolReason.DEPENDENCY_FAILURE, countAsFailure: false);
        }

        GitHubPollResult result = this.EVALUATE_VERIFIED_EMAILS(emailsPayload.Span, allowUnboundVerifiedEmail);
        if (result.IsSuccess)
        {
            _ = connection.Attributes?.Remove(s_deviceSessionKey);
        }

        return result;
    }

    private GitHubPollResult EVALUATE_VERIFIED_EMAILS(ReadOnlySpan<byte> json, bool allowUnboundVerifiedEmail)
    {
        bool anyVerified = false;
        PermissionLevel explicitSecondaryLevel = PermissionLevel.NONE;
        string? explicitSecondaryEmail = null;
        PermissionLevel fallbackPrimaryLevel = PermissionLevel.NONE;
        string? fallbackPrimaryEmail = null;
        PermissionLevel fallbackSecondaryLevel = PermissionLevel.NONE;
        string? fallbackSecondaryEmail = null;
        string? unboundPrimaryEmail = null;
        string? unboundSecondaryEmail = null;
        Span<char> emailBuffer = stackalloc char[IdentityAccess.MaxUriOrEmailLength];

        try
        {
            Utf8JsonReader reader = new(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return GitHubPollResult.Fail(ProtocolReason.UNAUTHORIZED, countAsFailure: true);
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                int emailLen = 0;
                bool verified = false;
                bool primary = false;

                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        continue;
                    }

                    if (reader.ValueTextEquals("email"u8))
                    {
                        if (reader.Read() &&
                            reader.TokenType == JsonTokenType.String &&
                            !reader.HasValueSequence &&
                            reader.ValueSpan.Length > 0 &&
                            reader.ValueSpan.Length <= emailBuffer.Length)
                        {
                            emailLen = reader.CopyString(emailBuffer);
                        }
                        else
                        {
                            reader.Skip();
                        }
                    }
                    else if (reader.ValueTextEquals("verified"u8))
                    {
                        verified = READ_BOOL(ref reader);
                    }
                    else if (reader.ValueTextEquals("primary"u8))
                    {
                        primary = READ_BOOL(ref reader);
                    }
                    else if (reader.Read())
                    {
                        reader.Skip();
                    }
                }

                if (!verified || emailLen <= 0)
                {
                    continue;
                }

                anyVerified = true;
                ReadOnlySpan<char> emailSpan = emailBuffer[..emailLen];
                if (_policy.TryResolve(emailSpan, out PermissionLevel level, out bool isFallback, out string normalizedEmail))
                {
                    if (!isFallback)
                    {
                        if (primary)
                        {
                            return GitHubPollResult.Success(level, normalizedEmail);
                        }

                        if (explicitSecondaryEmail is null)
                        {
                            explicitSecondaryLevel = level;
                            explicitSecondaryEmail = normalizedEmail;
                        }
                    }
                    else if (primary)
                    {
                        if (fallbackPrimaryEmail is null)
                        {
                            fallbackPrimaryLevel = level;
                            fallbackPrimaryEmail = normalizedEmail;
                        }
                    }
                    else if (fallbackSecondaryEmail is null)
                    {
                        fallbackSecondaryLevel = level;
                        fallbackSecondaryEmail = normalizedEmail;
                    }
                }
                else if (allowUnboundVerifiedEmail &&
                         ((primary && unboundPrimaryEmail is null) || (!primary && unboundSecondaryEmail is null)) &&
                         AccessPolicy.TryNormalizeEmail(emailSpan, out string normalizedUnbound))
                {
                    if (primary)
                    {
                        unboundPrimaryEmail = normalizedUnbound;
                    }
                    else
                    {
                        unboundSecondaryEmail = normalizedUnbound;
                    }
                }
            }
        }
        catch (JsonException)
        {
            return GitHubPollResult.Fail(ProtocolReason.UNAUTHORIZED, countAsFailure: true);
        }

        if (explicitSecondaryEmail is not null)
        {
            return GitHubPollResult.Success(explicitSecondaryLevel, explicitSecondaryEmail);
        }

        if (fallbackPrimaryEmail is not null)
        {
            return GitHubPollResult.Success(fallbackPrimaryLevel, fallbackPrimaryEmail);
        }

        if (fallbackSecondaryEmail is not null)
        {
            return GitHubPollResult.Success(fallbackSecondaryLevel, fallbackSecondaryEmail);
        }

        if (allowUnboundVerifiedEmail)
        {
            string? unboundCandidate = unboundPrimaryEmail ?? unboundSecondaryEmail;
            if (unboundCandidate is not null)
            {
                return GitHubPollResult.Success(PermissionLevel.NONE, unboundCandidate);
            }
        }

        return GitHubPollResult.Fail(
            anyVerified ? ProtocolReason.FORBIDDEN : ProtocolReason.UNAUTHORIZED,
            countAsFailure: true);
    }

    private static GitHubDeviceSession GET_OR_CREATE_SESSION(IConnection connection)
    {
        if (connection.Attributes is not { } attrs)
        {
            return new GitHubDeviceSession();
        }

        if (attrs.TryGetValue(s_deviceSessionKey, out object? raw) && raw is GitHubDeviceSession existing)
        {
            return existing;
        }

        GitHubDeviceSession created = new();
        if (attrs.TryAdd(s_deviceSessionKey, created))
        {
            return created;
        }

        return attrs.TryGetValue(s_deviceSessionKey, out raw) && raw is GitHubDeviceSession raced
            ? raced
            : created;
    }

    private static GitHubDeviceSession? GET_SESSION(IConnection connection)
    {
        if (connection.Attributes is { } attrs &&
            attrs.TryGetValue(s_deviceSessionKey, out object? raw) &&
            raw is GitHubDeviceSession existing)
        {
            return existing;
        }

        return null;
    }

    private static byte[] BUILD_DEVICE_CODE_REQUEST(string clientId)
    {
        byte[] scratch = BufferLease.ByteArrayPool.Rent(128 + (clientId.Length * 3));
        try
        {
            FixedArrayBufferWriter writerTarget = new(scratch);
            using (Utf8JsonWriter writer = new(writerTarget))
            {
                writer.WriteStartObject();
                writer.WriteString("client_id", clientId);
                writer.WriteString("scope", "user:email");
                writer.WriteEndObject();
            }

            return scratch.AsSpan(0, writerTarget.WrittenCount).ToArray();
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(scratch);
        }
    }

    private static int WRITE_ACCESS_TOKEN_REQUEST(string clientId, string deviceCode, byte[] destination)
    {
        FixedArrayBufferWriter writerTarget = new(destination);
        using (Utf8JsonWriter writer = new(writerTarget))
        {
            writer.WriteStartObject();
            writer.WriteString("client_id", clientId);
            writer.WriteString("device_code", deviceCode);
            writer.WriteString("grant_type", "urn:ietf:params:oauth:grant-type:device_code");
            writer.WriteEndObject();
        }

        return writerTarget.WrittenCount;
    }

    private static bool TRY_PARSE_DEVICE_CODE_RESPONSE(
        ReadOnlySpan<byte> json,
        out string? deviceCode,
        out string? userCode,
        out string? verificationUri,
        out int expiresIn,
        out int interval)
    {
        deviceCode = null;
        userCode = null;
        verificationUri = null;
        expiresIn = 0;
        interval = 0;

        try
        {
            Utf8JsonReader reader = new(json);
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

                if (reader.ValueTextEquals("device_code"u8))
                {
                    deviceCode = READ_STRING(ref reader);
                }
                else if (reader.ValueTextEquals("user_code"u8))
                {
                    userCode = READ_STRING(ref reader);
                }
                else if (reader.ValueTextEquals("verification_uri"u8))
                {
                    verificationUri = READ_STRING(ref reader);
                }
                else if (reader.ValueTextEquals("expires_in"u8))
                {
                    expiresIn = READ_INT32(ref reader);
                }
                else if (reader.ValueTextEquals("interval"u8))
                {
                    interval = READ_INT32(ref reader);
                }
                else if (reader.Read())
                {
                    reader.Skip();
                }
            }

            return !string.IsNullOrEmpty(deviceCode) &&
                   !string.IsNullOrEmpty(userCode) &&
                   !string.IsNullOrEmpty(verificationUri);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TRY_PARSE_TOKEN_RESPONSE(
        ReadOnlySpan<byte> json,
        out string? accessToken,
        out int errorKind)
    {
        accessToken = null;
        errorKind = 0;

        try
        {
            Utf8JsonReader reader = new(json);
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

                if (reader.ValueTextEquals("access_token"u8))
                {
                    accessToken = READ_STRING(ref reader);
                }
                else if (reader.ValueTextEquals("error"u8))
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        if (reader.ValueTextEquals("authorization_pending"u8))
                        {
                            errorKind = 1;
                        }
                        else if (reader.ValueTextEquals("slow_down"u8))
                        {
                            errorKind = 2;
                        }
                        else if (reader.ValueTextEquals("expired_token"u8))
                        {
                            errorKind = 3;
                        }
                        else if (reader.ValueTextEquals("access_denied"u8))
                        {
                            errorKind = 4;
                        }
                        else
                        {
                            errorKind = 5;
                        }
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

            return !string.IsNullOrEmpty(accessToken) || errorKind != 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? READ_STRING(ref Utf8JsonReader reader)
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

    private static int READ_INT32(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return 0;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int val))
        {
            return val;
        }

        reader.Skip();
        return 0;
    }

    private static bool READ_BOOL(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            return false;
        }

        if (reader.TokenType == JsonTokenType.True)
        {
            return true;
        }

        if (reader.TokenType == JsonTokenType.False)
        {
            return false;
        }

        reader.Skip();
        return false;
    }

    private sealed class GitHubDeviceSession
    {
        public readonly Lock Gate = new();
        public string? DeviceCode;
        public ushort IntervalSeconds;
        public DateTimeOffset ExpiresAtUtc;
        public DateTimeOffset NextPollAllowedUtc;
        public int StartCount;

        public void ClearPending()
        {
            DeviceCode = null;
            IntervalSeconds = 0;
            ExpiresAtUtc = default;
            NextPollAllowedUtc = default;
        }
    }

    private sealed class FixedArrayBufferWriter(byte[] buffer) : IBufferWriter<byte>
    {
        private readonly byte[] _buffer = buffer;

        public int WrittenCount { get; private set; }

        public void Advance(int count) => this.WrittenCount += count;

        public Memory<byte> GetMemory(int sizeHint = 0) => _buffer.AsMemory(this.WrittenCount);

        public Span<byte> GetSpan(int sizeHint = 0) => _buffer.AsSpan(this.WrittenCount);
    }
}

internal readonly struct GitHubStartResult
{
    public ProtocolReason Reason { get; }

    public string? UserCode { get; }

    public string? VerificationUri { get; }

    public ushort IntervalSeconds { get; }

    public ushort ExpiresInSeconds { get; }

    public bool IsSuccess => this.Reason == ProtocolReason.NONE && !string.IsNullOrEmpty(this.UserCode);

    private GitHubStartResult(
        ProtocolReason reason,
        string? userCode,
        string? verificationUri,
        ushort intervalSeconds,
        ushort expiresInSeconds)
    {
        this.Reason = reason;
        this.UserCode = userCode;
        this.VerificationUri = verificationUri;
        this.IntervalSeconds = intervalSeconds;
        this.ExpiresInSeconds = expiresInSeconds;
    }

    public static GitHubStartResult Challenge(
        string userCode,
        string verificationUri,
        ushort intervalSeconds,
        ushort expiresInSeconds)
        => new(ProtocolReason.NONE, userCode, verificationUri, intervalSeconds, expiresInSeconds);

    public static GitHubStartResult Fail(ProtocolReason reason) => new(reason, null, null, 0, 0);
}

internal readonly struct GitHubPollResult
{
    public bool IsPending { get; }

    public bool CountAsFailure { get; }

    public ProtocolReason Reason { get; }

    public PermissionLevel Level { get; }

    public string? VerifiedEmail { get; }

    public ushort IntervalSeconds { get; }

    public bool IsSuccess => !this.IsPending && this.Reason == ProtocolReason.NONE && !string.IsNullOrEmpty(this.VerifiedEmail);

    private GitHubPollResult(
        bool isPending,
        bool countAsFailure,
        ProtocolReason reason,
        PermissionLevel level,
        string? verifiedEmail,
        ushort intervalSeconds)
    {
        this.IsPending = isPending;
        this.CountAsFailure = countAsFailure;
        this.Reason = reason;
        this.Level = level;
        this.VerifiedEmail = verifiedEmail;
        this.IntervalSeconds = intervalSeconds;
    }

    public static GitHubPollResult Pending(ushort intervalSeconds)
        => new(true, false, ProtocolReason.NONE, PermissionLevel.NONE, null, intervalSeconds);

    public static GitHubPollResult Success(PermissionLevel level, string verifiedEmail)
        => new(false, false, ProtocolReason.NONE, level, verifiedEmail, 0);

    public static GitHubPollResult Fail(ProtocolReason reason, bool countAsFailure)
        => new(false, countAsFailure, reason, PermissionLevel.NONE, null, 0);
}
