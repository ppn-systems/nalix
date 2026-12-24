// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Identity.Contracts;
using Nalix.Identity.Internal;

namespace Nalix.Identity;

/// <summary>
/// Authenticates connections via Google/Microsoft OIDC <c>id_token</c> or GitHub Device Flow and grants configured permission levels.
/// </summary>
[PacketHandler("Nalix.IdentityAccess")]
public sealed class IdentityAccessHandlers
{
    private static readonly AttributeKey s_failedAttemptsKey = AttributeKey.FromName("Nalix.Identity.AuthFailures");

    private readonly IdentityAuthenticator _authenticator;

    private sealed class FailedAttemptCounter
    {
        public int Count;
    }

    internal IdentityAccessHandlers(IdentityAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(authenticator);
        _authenticator = authenticator;
    }

    /// <summary>
    /// Processes an <see cref="IdentityAccess"/> request and upgrades the connection permission level when authorized.
    /// </summary>
    /// <param name="context">The packet context containing the request packet and connection state.</param>
    /// <returns>The identity access response packet.</returns>
    [PacketEncryption(true)]
    [ReservedOpcodePermitted]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(ProtocolOpCode.IDENTITY_ACCESS)]
    public ValueTask<IdentityAccess> HandleAsync(IPacketContext<IdentityAccess> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Extract all request data synchronously before any await; PacketContext returns to the pool when HandleAsync completes.
        IdentityAccess request = context.Packet;
        IConnection connection = context.Connection;
        IdentityAccessStage stage = request.Stage;
        IdentityProvider provider = request.Provider;
        PermissionLevel requestedLevel = request.AccessLevel;

        bool isValid = request.Validate(out _);
        string tokenOrCode = request.TokenOrCode;

        bool isClientStage = stage is IdentityAccessStage.TOKEN_REQUEST
            or IdentityAccessStage.DEVICE_START
            or IdentityAccessStage.DEVICE_POLL;

        if (!isClientStage || !isValid)
        {
            return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.MALFORMED_PACKET));
        }

        if (GET_FAILURE_COUNT(connection) >= _authenticator.MaxFailedAttempts)
        {
            return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.RATE_LIMITED));
        }

        if (_authenticator.Policy.IsEmpty)
        {
            return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.FORBIDDEN));
        }

        if (stage == IdentityAccessStage.TOKEN_REQUEST)
        {
            OidcJwtVerifier? verifier = _authenticator.GetOidcVerifier(provider);
            if (verifier is null)
            {
                return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.OPERATION_UNSUPPORTED));
            }

            ValueTask<OidcVerificationResult> verifyTask = verifier.VerifyAsync(tokenOrCode);
            if (verifyTask.IsCompletedSuccessfully)
            {
                return new ValueTask<IdentityAccess>(
                    this.COMPLETE_TOKEN_REQUEST(connection, provider, requestedLevel, verifyTask.Result));
            }

            return this.AWAIT_TOKEN_REQUEST_ASYNC(connection, provider, requestedLevel, verifyTask);
        }

        GitHubDeviceAuthenticator? github = _authenticator.GitHubAuthenticator;
        if (github is null)
        {
            return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.OPERATION_UNSUPPORTED));
        }

        if (stage == IdentityAccessStage.DEVICE_START)
        {
            ValueTask<GitHubStartResult> startTask = github.StartAsync(connection, requestedLevel);
            return startTask.IsCompletedSuccessfully
                ? new ValueTask<IdentityAccess>(COMPLETE_DEVICE_START(provider, startTask.Result))
                : this.AWAIT_DEVICE_START_ASYNC(provider, startTask);
        }

        ValueTask<GitHubPollResult> pollTask = github.PollAsync(connection);
        return pollTask.IsCompletedSuccessfully
            ? new ValueTask<IdentityAccess>(this.COMPLETE_DEVICE_POLL(connection, provider, pollTask.Result))
            : this.AWAIT_DEVICE_POLL_ASYNC(connection, provider, pollTask);
    }

    private async ValueTask<IdentityAccess> AWAIT_TOKEN_REQUEST_ASYNC(
        IConnection connection,
        IdentityProvider provider,
        PermissionLevel requestedLevel,
        ValueTask<OidcVerificationResult> verifyTask)
    {
        OidcVerificationResult verification = await verifyTask.ConfigureAwait(false);
        return this.COMPLETE_TOKEN_REQUEST(connection, provider, requestedLevel, verification);
    }

    private IdentityAccess COMPLETE_TOKEN_REQUEST(
        IConnection connection,
        IdentityProvider provider,
        PermissionLevel requestedLevel,
        OidcVerificationResult verification)
    {
        if (!verification.IsSuccess)
        {
            _ = INCREMENT_FAILURE_COUNT(connection);
            return RESPONSE(provider, verification.Reason);
        }

        if (!_authenticator.Policy.IsAllowed(verification.VerifiedEmail!, requestedLevel, out string normalizedEmail))
        {
            _ = INCREMENT_FAILURE_COUNT(connection);
            return RESPONSE(provider, ProtocolReason.FORBIDDEN);
        }

        return this.GRANT_ACCESS(connection, provider, requestedLevel, normalizedEmail);
    }

    private async ValueTask<IdentityAccess> AWAIT_DEVICE_START_ASYNC(
        IdentityProvider provider,
        ValueTask<GitHubStartResult> startTask)
    {
        GitHubStartResult start = await startTask.ConfigureAwait(false);
        return COMPLETE_DEVICE_START(provider, start);
    }

    private static IdentityAccess COMPLETE_DEVICE_START(IdentityProvider provider, GitHubStartResult start)
    {
        if (!start.IsSuccess)
        {
            return RESPONSE(provider, start.Reason);
        }

        IdentityAccess challenge = PacketFactory<IdentityAccess>.Acquire().Value;
        challenge.InitializeDeviceChallenge(
            provider,
            start.UserCode!,
            start.VerificationUri!,
            start.IntervalSeconds,
            start.ExpiresInSeconds);
        return challenge;
    }

    private async ValueTask<IdentityAccess> AWAIT_DEVICE_POLL_ASYNC(
        IConnection connection,
        IdentityProvider provider,
        ValueTask<GitHubPollResult> pollTask)
    {
        GitHubPollResult poll = await pollTask.ConfigureAwait(false);
        return this.COMPLETE_DEVICE_POLL(connection, provider, poll);
    }

    private IdentityAccess COMPLETE_DEVICE_POLL(
        IConnection connection,
        IdentityProvider provider,
        GitHubPollResult poll)
    {
        if (poll.IsPending)
        {
            IdentityAccess pending = PacketFactory<IdentityAccess>.Acquire().Value;
            pending.InitializeDevicePending(provider, poll.IntervalSeconds);
            return pending;
        }

        if (!poll.IsSuccess)
        {
            if (poll.CountAsFailure)
            {
                _ = INCREMENT_FAILURE_COUNT(connection);
            }

            return RESPONSE(provider, poll.Reason);
        }

        return this.GRANT_ACCESS(connection, provider, poll.GrantedLevel, poll.VerifiedEmail!);
    }

    private IdentityAccess GRANT_ACCESS(
        IConnection connection,
        IdentityProvider provider,
        PermissionLevel grantedLevel,
        string normalizedEmail)
    {
        RESET_FAILURE_COUNT(connection);

        // Set the exact authorized level requested so StrictMatch handlers (such as OBSERVER = 22) match cleanly.
        connection.Level = grantedLevel;
        if (_authenticator.SetConnectionUserId)
        {
            connection.UserId = normalizedEmail;
        }

        connection.SetIdentity(new VerifiedIdentity(
            normalizedEmail,
            provider,
            grantedLevel,
            _authenticator.TimeProvider.GetUtcNow()));

        return RESPONSE(provider, ProtocolReason.NONE, grantedLevel, normalizedEmail);
    }

    private static int GET_FAILURE_COUNT(IConnection connection)
    {
        if (connection.Attributes is { } attrs &&
            attrs.TryGetValue(s_failedAttemptsKey, out object? val) &&
            val is FailedAttemptCounter counter)
        {
            return Volatile.Read(ref counter.Count);
        }

        return 0;
    }

    private static int INCREMENT_FAILURE_COUNT(IConnection connection)
    {
        if (connection.Attributes is not { } attrs)
        {
            return 0;
        }

        if (!attrs.TryGetValue(s_failedAttemptsKey, out object? val) || val is not FailedAttemptCounter counter)
        {
            FailedAttemptCounter created = new();
            if (attrs.TryAdd(s_failedAttemptsKey, created))
            {
                counter = created;
            }
            else if (attrs.TryGetValue(s_failedAttemptsKey, out val) && val is FailedAttemptCounter existing)
            {
                counter = existing;
            }
            else
            {
                return 0;
            }
        }

        return Interlocked.Increment(ref counter.Count);
    }

    private static void RESET_FAILURE_COUNT(IConnection connection)
    {
        if (connection.Attributes is { } attrs &&
            attrs.TryGetValue(s_failedAttemptsKey, out object? val) &&
            val is FailedAttemptCounter counter)
        {
            Volatile.Write(ref counter.Count, 0);
        }
    }

    private static IdentityAccess RESPONSE(
        IdentityProvider provider,
        ProtocolReason reason,
        PermissionLevel grantedLevel = PermissionLevel.NONE,
        string verifiedEmail = "")
    {
        IdentityAccess response = PacketFactory<IdentityAccess>.Acquire().Value;
        response.InitializeResponse(provider, reason, grantedLevel, verifiedEmail);
        return response;
    }
}
