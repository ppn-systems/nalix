// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;

namespace Nalix.Identity.Internal;

internal sealed class GitHubDeviceAuthenticator
{
    private const int MaxStartsPerConnection = 5;
    private static readonly Uri s_deviceCodeUri = new("https://github.com/login/device/code", UriKind.Absolute);
    private static readonly Uri s_accessTokenUri = new("https://github.com/login/oauth/access_token", UriKind.Absolute);
    private static readonly Uri s_userEmailsUri = new("https://api.github.com/user/emails", UriKind.Absolute);
    private static readonly AttributeKey s_deviceSessionKey = AttributeKey.FromName("Nalix.Identity.GitHubDevice");

    private readonly HttpClient _httpClient;
    private readonly string _clientId;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _deviceFlowTimeout;
    private readonly AccessPolicy _policy;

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
        _timeProvider = timeProvider;
        _deviceFlowTimeout = deviceFlowTimeout > TimeSpan.Zero ? deviceFlowTimeout : TimeSpan.FromMinutes(5);
        _policy = policy;
    }

    public async ValueTask<GitHubStartResult> StartAsync(
        IConnection connection,
        PermissionLevel requestedLevel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        GitHubDeviceSession session = GET_OR_CREATE_SESSION(connection);
        lock (session.Gate)
        {
            if (session.StartCount >= MaxStartsPerConnection)
            {
                return GitHubStartResult.Fail(ProtocolReason.RATE_LIMITED);
            }

            session.StartCount++;
            session.ClearPending();
        }

        string requestJson = BUILD_DEVICE_CODE_REQUEST(_clientId);
        using HttpRequestMessage request = new(HttpMethod.Post, s_deviceCodeUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return GitHubStartResult.Fail(ProtocolReason.DEPENDENCY_FAILURE);
        }

        byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!TRY_PARSE_DEVICE_CODE_RESPONSE(
                payload,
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
            session.RequestedLevel = requestedLevel;
            session.IntervalSeconds = (ushort)boundedInterval;
            session.ExpiresAtUtc = now.AddSeconds(boundedExpires);
            session.NextPollAllowedUtc = now.AddSeconds(boundedInterval);
        }

        return GitHubStartResult.Challenge(userCode!, verificationUri!, (ushort)boundedInterval, (ushort)boundedExpires);
    }

    public async ValueTask<GitHubPollResult> PollAsync(
        IConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        GitHubDeviceSession? session = GET_SESSION(connection);
        if (session is null)
        {
            return GitHubPollResult.Fail(ProtocolReason.STATE_VIOLATION, countAsFailure: false);
        }

        string? deviceCode;
        PermissionLevel requestedLevel;
        ushort intervalSeconds;
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (session.Gate)
        {
            if (string.IsNullOrEmpty(session.DeviceCode) || session.RequestedLevel == PermissionLevel.NONE)
            {
                return GitHubPollResult.Fail(ProtocolReason.STATE_VIOLATION, countAsFailure: false);
            }

            if (now >= session.ExpiresAtUtc)
            {
                session.ClearPending();
                return GitHubPollResult.Fail(ProtocolReason.TOKEN_EXPIRED, countAsFailure: true);
            }

            if (now < session.NextPollAllowedUtc)
            {
                return GitHubPollResult.Pending(session.IntervalSeconds);
            }

            deviceCode = session.DeviceCode;
            requestedLevel = session.RequestedLevel;
            intervalSeconds = session.IntervalSeconds;
            session.NextPollAllowedUtc = now.AddSeconds(intervalSeconds);
        }

        string pollJson = BUILD_ACCESS_TOKEN_REQUEST(_clientId, deviceCode!);
        using HttpRequestMessage tokenRequest = new(HttpMethod.Post, s_accessTokenUri);
        tokenRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        tokenRequest.Content = new StringContent(pollJson, Encoding.UTF8, "application/json");

        using HttpResponseMessage tokenResponse = await _httpClient.SendAsync(tokenRequest, cancellationToken).ConfigureAwait(false);
        if (!tokenResponse.IsSuccessStatusCode)
        {
            return GitHubPollResult.Fail(ProtocolReason.DEPENDENCY_FAILURE, countAsFailure: false);
        }

        byte[] tokenPayload = await tokenResponse.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (!TRY_PARSE_TOKEN_RESPONSE(tokenPayload, out string? accessToken, out string? error))
        {
            return GitHubPollResult.Fail(ProtocolReason.DEPENDENCY_FAILURE, countAsFailure: false);
        }

        if (string.IsNullOrEmpty(accessToken))
        {
            if (string.Equals(error, "authorization_pending", StringComparison.Ordinal))
            {
                return GitHubPollResult.Pending(intervalSeconds);
            }

            if (string.Equals(error, "slow_down", StringComparison.Ordinal))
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

            if (string.Equals(error, "expired_token", StringComparison.Ordinal))
            {
                lock (session.Gate)
                {
                    session.ClearPending();
                }

                return GitHubPollResult.Fail(ProtocolReason.TOKEN_EXPIRED, countAsFailure: true);
            }

            if (string.Equals(error, "access_denied", StringComparison.Ordinal))
            {
                lock (session.Gate)
                {
                    session.ClearPending();
                }

                return GitHubPollResult.Fail(ProtocolReason.UNAUTHORIZED, countAsFailure: true);
            }

            return GitHubPollResult.Fail(ProtocolReason.UNAUTHORIZED, countAsFailure: true);
        }

        // Device code is single-use once exchanged for an access token.
        lock (session.Gate)
        {
            session.ClearPending();
        }

        using HttpRequestMessage emailsRequest = new(HttpMethod.Get, s_userEmailsUri);
        emailsRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        emailsRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        emailsRequest.Headers.UserAgent.ParseAdd("Nalix-Identity/1.0");

        using HttpResponseMessage emailsResponse = await _httpClient.SendAsync(emailsRequest, cancellationToken).ConfigureAwait(false);
        if (!emailsResponse.IsSuccessStatusCode)
        {
            return GitHubPollResult.Fail(ProtocolReason.DEPENDENCY_FAILURE, countAsFailure: false);
        }

        byte[] emailsPayload = await emailsResponse.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        List<GitHubEmailEntry> verifiedEmails = PARSE_VERIFIED_EMAILS(emailsPayload);
        if (verifiedEmails.Count == 0)
        {
            return GitHubPollResult.Fail(ProtocolReason.UNAUTHORIZED, countAsFailure: true);
        }

        // Prefer the primary verified email first, then any secondary verified email matching the policy.
        for (int pass = 0; pass < 2; pass++)
        {
            bool wantPrimary = pass == 0;
            for (int i = 0; i < verifiedEmails.Count; i++)
            {
                GitHubEmailEntry entry = verifiedEmails[i];
                if (entry.IsPrimary != wantPrimary)
                {
                    continue;
                }

                if (_policy.IsAllowed(entry.Email, requestedLevel, out string normalizedEmail))
                {
                    return GitHubPollResult.Success(requestedLevel, normalizedEmail);
                }
            }
        }

        return GitHubPollResult.Fail(ProtocolReason.FORBIDDEN, countAsFailure: true);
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
        attrs[s_deviceSessionKey] = created;
        return created;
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

    private static string BUILD_DEVICE_CODE_REQUEST(string clientId)
    {
        ArrayBufferWriter<byte> buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("client_id", clientId);
            writer.WriteString("scope", "user:email");
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BUILD_ACCESS_TOKEN_REQUEST(string clientId, string deviceCode)
    {
        ArrayBufferWriter<byte> buffer = new(256);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("client_id", clientId);
            writer.WriteString("device_code", deviceCode);
            writer.WriteString("grant_type", "urn:ietf:params:oauth:grant-type:device_code");
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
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
        out string? error)
    {
        accessToken = null;
        error = null;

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
                    error = READ_STRING(ref reader);
                }
                else if (reader.Read())
                {
                    reader.Skip();
                }
            }

            return !string.IsNullOrEmpty(accessToken) || !string.IsNullOrEmpty(error);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<GitHubEmailEntry> PARSE_VERIFIED_EMAILS(ReadOnlySpan<byte> json)
    {
        List<GitHubEmailEntry> list = [];

        try
        {
            Utf8JsonReader reader = new(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            {
                return list;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    reader.Skip();
                    continue;
                }

                string? email = null;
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
                        email = READ_STRING(ref reader);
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

                if (verified && !string.IsNullOrWhiteSpace(email))
                {
                    list.Add(new GitHubEmailEntry(email, primary));
                }
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return list;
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
        public PermissionLevel RequestedLevel;
        public ushort IntervalSeconds;
        public DateTimeOffset ExpiresAtUtc;
        public DateTimeOffset NextPollAllowedUtc;
        public int StartCount;

        public void ClearPending()
        {
            this.DeviceCode = null;
            this.RequestedLevel = PermissionLevel.NONE;
            this.IntervalSeconds = 0;
            this.ExpiresAtUtc = default;
            this.NextPollAllowedUtc = default;
        }
    }

    private readonly struct GitHubEmailEntry(string email, bool isPrimary)
    {
        public string Email { get; } = email;

        public bool IsPrimary { get; } = isPrimary;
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

    public PermissionLevel GrantedLevel { get; }

    public string? VerifiedEmail { get; }

    public ushort IntervalSeconds { get; }

    public bool IsSuccess => !this.IsPending && this.Reason == ProtocolReason.NONE && !string.IsNullOrEmpty(this.VerifiedEmail);

    private GitHubPollResult(
        bool isPending,
        bool countAsFailure,
        ProtocolReason reason,
        PermissionLevel grantedLevel,
        string? verifiedEmail,
        ushort intervalSeconds)
    {
        this.IsPending = isPending;
        this.CountAsFailure = countAsFailure;
        this.Reason = reason;
        this.GrantedLevel = grantedLevel;
        this.VerifiedEmail = verifiedEmail;
        this.IntervalSeconds = intervalSeconds;
    }

    public static GitHubPollResult Pending(ushort intervalSeconds)
        => new(true, false, ProtocolReason.NONE, PermissionLevel.NONE, null, intervalSeconds);

    public static GitHubPollResult Success(PermissionLevel grantedLevel, string verifiedEmail)
        => new(false, false, ProtocolReason.NONE, grantedLevel, verifiedEmail, 0);

    public static GitHubPollResult Fail(ProtocolReason reason, bool countAsFailure)
        => new(false, countAsFailure, reason, PermissionLevel.NONE, null, 0);
}
