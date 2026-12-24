// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Framework.Injection;
using Nalix.Identity.Contracts;
using Nalix.Identity.Internal;
using Nalix.Runtime.Extensions;

namespace Nalix.Identity;

/// <summary>
/// Authenticates connections via Google/Microsoft/Apple/Custom OIDC <c>id_token</c> or GitHub Device Flow
/// and assigns the server-resolved <see cref="PermissionLevel"/>.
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
    /// Processes an <see cref="IdentityAccess"/> request and assigns the server-resolved permission level when authorized.
    /// </summary>
    /// <param name="context">The packet context containing the request packet and connection state.</param>
    /// <returns>The identity access response packet.</returns>
    [PacketEncryption(true)]
    [ReservedOpcodePermitted]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketOpcode(ProtocolOpCode.IDENTITY_ACCESS)]
    public ValueTask<IdentityAccess> HandleAsync(IPacketContext<IdentityAccess> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Extract all request data synchronously before any await; PacketContext returns to the pool when HandleAsync completes.
        IdentityAccess request = context.Packet;
        IConnection connection = context.Connection;
        CancellationToken cancellationToken = context.CancellationToken;
        IdentityAccessStage stage = request.Stage;
        IdentityProvider provider = request.Provider;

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

        IIdentityAccessResolver? customResolver = _authenticator.ResolveAccessResolver();
        if (customResolver is null && _authenticator.Policy.IsEmpty)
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

            ValueTask<OidcVerificationResult> verifyTask = verifier.VerifyAsync(tokenOrCode, cancellationToken);
            if (verifyTask.IsCompletedSuccessfully)
            {
                return this.COMPLETE_TOKEN_REQUEST_ASYNC(connection, provider, verifyTask.Result, customResolver, cancellationToken);
            }

            return this.AWAIT_TOKEN_REQUEST_ASYNC(connection, provider, verifyTask, customResolver, cancellationToken);
        }

        GitHubDeviceAuthenticator? github = _authenticator.GitHubAuthenticator;
        if (github is null)
        {
            return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.OPERATION_UNSUPPORTED));
        }

        if (stage == IdentityAccessStage.DEVICE_START)
        {
            ValueTask<GitHubStartResult> startTask = github.StartAsync(connection, cancellationToken);
            return startTask.IsCompletedSuccessfully
                ? new ValueTask<IdentityAccess>(COMPLETE_DEVICE_START(provider, startTask.Result))
                : this.AWAIT_DEVICE_START_ASYNC(provider, startTask);
        }

        ValueTask<GitHubPollResult> pollTask = github.PollAsync(connection, allowUnboundVerifiedEmail: customResolver is not null, cancellationToken);
        return pollTask.IsCompletedSuccessfully
            ? this.COMPLETE_DEVICE_POLL_ASYNC(connection, provider, pollTask.Result, customResolver, cancellationToken)
            : this.AWAIT_DEVICE_POLL_ASYNC(connection, provider, pollTask, customResolver, cancellationToken);
    }

    private async ValueTask<IdentityAccess> AWAIT_TOKEN_REQUEST_ASYNC(
        IConnection connection,
        IdentityProvider provider,
        ValueTask<OidcVerificationResult> verifyTask,
        IIdentityAccessResolver? customResolver,
        CancellationToken cancellationToken)
    {
        OidcVerificationResult verification = await verifyTask.ConfigureAwait(false);
        return await this.COMPLETE_TOKEN_REQUEST_ASYNC(connection, provider, verification, customResolver, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<IdentityAccess> COMPLETE_TOKEN_REQUEST_ASYNC(
        IConnection connection,
        IdentityProvider provider,
        OidcVerificationResult verification,
        IIdentityAccessResolver? customResolver,
        CancellationToken cancellationToken)
    {
        if (!verification.IsSuccess)
        {
            _ = INCREMENT_FAILURE_COUNT(connection);
            return new ValueTask<IdentityAccess>(RESPONSE(provider, verification.Reason));
        }

        bool matched = _authenticator.Policy.TryResolve(verification.VerifiedEmail!, out PermissionLevel configuredLevel, out string normalizedEmail);
        if (customResolver is null)
        {
            if (!matched)
            {
                _ = INCREMENT_FAILURE_COUNT(connection);
                return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.FORBIDDEN));
            }

            return this.GRANT_ACCESS_ASYNC(connection, provider, configuredLevel, normalizedEmail, verification.Subject, normalizedEmail, cancellationToken);
        }

        if (!matched && !AccessPolicy.TryNormalizeEmail(verification.VerifiedEmail!, out normalizedEmail))
        {
            _ = INCREMENT_FAILURE_COUNT(connection);
            return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.FORBIDDEN));
        }

        return this.RESOLVE_CUSTOM_ACCESS_ASYNC(
            connection,
            provider,
            normalizedEmail,
            verification.Subject,
            configuredLevel,
            customResolver,
            cancellationToken);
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
        ValueTask<GitHubPollResult> pollTask,
        IIdentityAccessResolver? customResolver,
        CancellationToken cancellationToken)
    {
        GitHubPollResult poll = await pollTask.ConfigureAwait(false);
        return await this.COMPLETE_DEVICE_POLL_ASYNC(connection, provider, poll, customResolver, cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<IdentityAccess> COMPLETE_DEVICE_POLL_ASYNC(
        IConnection connection,
        IdentityProvider provider,
        GitHubPollResult poll,
        IIdentityAccessResolver? customResolver,
        CancellationToken cancellationToken)
    {
        if (poll.IsPending)
        {
            IdentityAccess pending = PacketFactory<IdentityAccess>.Acquire().Value;
            pending.InitializeDevicePending(provider, poll.IntervalSeconds);
            return new ValueTask<IdentityAccess>(pending);
        }

        if (!poll.IsSuccess)
        {
            if (poll.CountAsFailure)
            {
                _ = INCREMENT_FAILURE_COUNT(connection);
            }

            return new ValueTask<IdentityAccess>(RESPONSE(provider, poll.Reason));
        }

        if (customResolver is null)
        {
            return this.GRANT_ACCESS_ASYNC(connection, provider, poll.GrantedLevel, poll.VerifiedEmail!, string.Empty, poll.VerifiedEmail!, cancellationToken);
        }

        return this.RESOLVE_CUSTOM_ACCESS_ASYNC(
            connection,
            provider,
            poll.VerifiedEmail!,
            string.Empty,
            poll.GrantedLevel,
            customResolver,
            cancellationToken);
    }

    private async ValueTask<IdentityAccess> RESOLVE_CUSTOM_ACCESS_ASYNC(
        IConnection connection,
        IdentityProvider provider,
        string normalizedEmail,
        string subject,
        PermissionLevel configuredLevel,
        IIdentityAccessResolver customResolver,
        CancellationToken cancellationToken)
    {
        IdentityPrincipal principal = new(provider, normalizedEmail, subject);
        IdentityAccessDecision decision = await customResolver.ResolveAsync(
            connection,
            principal,
            configuredLevel,
            cancellationToken).ConfigureAwait(false);

        if (!decision.IsAllowed)
        {
            _ = INCREMENT_FAILURE_COUNT(connection);
            return RESPONSE(provider, decision.Reason);
        }

        string targetUserId = string.IsNullOrWhiteSpace(decision.UserId) ? normalizedEmail : decision.UserId.Trim();
        return await this.GRANT_ACCESS_ASYNC(
            connection,
            provider,
            decision.GrantedLevel,
            normalizedEmail,
            subject,
            targetUserId,
            cancellationToken).ConfigureAwait(false);
    }

    private ValueTask<IdentityAccess> GRANT_ACCESS_ASYNC(
        IConnection connection,
        IdentityProvider provider,
        PermissionLevel grantedLevel,
        string normalizedEmail,
        string subject,
        string targetUserId,
        CancellationToken cancellationToken)
    {
        RESET_FAILURE_COUNT(connection);

        connection.Level = grantedLevel;
        connection.SetIdentity(new VerifiedIdentity(
            normalizedEmail,
            provider,
            grantedLevel,
            _authenticator.TimeProvider.GetUtcNow(),
            subject));

        if (_authenticator.SetConnectionUserId)
        {
            if (InstanceManager.Instance.GetExistingInstance<IConnectionGroupRegistry>() is { } groups)
            {
                return MAP_USER_AND_RESPOND_ASYNC(groups, targetUserId, connection, provider, grantedLevel, normalizedEmail, cancellationToken);
            }

            connection.UserId = targetUserId;
        }

        return new ValueTask<IdentityAccess>(RESPONSE(provider, ProtocolReason.NONE, grantedLevel, normalizedEmail));
    }

    private static async ValueTask<IdentityAccess> MAP_USER_AND_RESPOND_ASYNC(
        IConnectionGroupRegistry groups,
        string targetUserId,
        IConnection connection,
        IdentityProvider provider,
        PermissionLevel grantedLevel,
        string normalizedEmail,
        CancellationToken cancellationToken)
    {
        await groups.MapToUserAsync(targetUserId, connection, cancellationToken).ConfigureAwait(false);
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
        if (connection.Attributes is { } attrs)
        {
            _ = attrs.Remove(s_failedAttemptsKey);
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
