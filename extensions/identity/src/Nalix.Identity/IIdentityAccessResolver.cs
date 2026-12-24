// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Identity.Contracts;

namespace Nalix.Identity;

/// <summary>
/// Represents the verified external identity claims passed to an <see cref="IIdentityAccessResolver"/>.
/// </summary>
public readonly struct IdentityPrincipal
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IdentityPrincipal"/> struct.
    /// </summary>
    /// <param name="provider">The external identity provider that authenticated the user.</param>
    /// <param name="email">The normalized verified email address.</param>
    /// <param name="subject">The immutable OIDC <c>sub</c> identifier when available, or an empty string.</param>
    public IdentityPrincipal(IdentityProvider provider, string email, string subject = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        this.Provider = provider;
        this.Email = email;
        this.Subject = subject ?? string.Empty;
    }

    /// <summary>
    /// Gets the external identity provider that authenticated the user.
    /// </summary>
    public IdentityProvider Provider { get; }

    /// <summary>
    /// Gets the normalized verified email address.
    /// </summary>
    public string Email { get; }

    /// <summary>
    /// Gets the immutable OIDC <c>sub</c> identifier when provided by the issuer, or an empty string.
    /// </summary>
    public string Subject { get; }
}

/// <summary>
/// Represents the authorization decision returned by an <see cref="IIdentityAccessResolver"/>.
/// </summary>
public readonly struct IdentityAccessDecision
{
    private IdentityAccessDecision(ProtocolReason reason, PermissionLevel grantedLevel, string? userId)
    {
        this.Reason = reason;
        this.GrantedLevel = grantedLevel;
        this.UserId = userId;
    }

    /// <summary>
    /// Gets the denial reason, or <see cref="ProtocolReason.NONE"/> when access is granted.
    /// </summary>
    public ProtocolReason Reason { get; }

    /// <summary>
    /// Gets the granted <see cref="PermissionLevel"/>, or <see cref="PermissionLevel.NONE"/> when denied.
    /// </summary>
    public PermissionLevel GrantedLevel { get; }

    /// <summary>
    /// Gets an optional user identifier override to assign to <see cref="IConnection.UserId"/> when authorized.
    /// When <see langword="null"/> or whitespace, the normalized verified email is used.
    /// </summary>
    public string? UserId { get; }

    /// <summary>
    /// Gets a value indicating whether access was granted.
    /// </summary>
    public bool IsAllowed => this.Reason == ProtocolReason.NONE && this.GrantedLevel != PermissionLevel.NONE;

    /// <summary>
    /// Grants access with the specified <paramref name="grantedLevel"/> and optional <paramref name="userId"/> override.
    /// </summary>
    /// <param name="grantedLevel">The transport permission level to assign to the connection.</param>
    /// <param name="userId">Optional application/account identifier to store on <see cref="IConnection.UserId"/>.</param>
    public static IdentityAccessDecision Allow(PermissionLevel grantedLevel, string? userId = null)
    {
        if (grantedLevel == PermissionLevel.NONE || !Enum.IsDefined(grantedLevel))
        {
            throw new ArgumentOutOfRangeException(
                nameof(grantedLevel),
                grantedLevel,
                "A defined non-NONE PermissionLevel is required.");
        }

        return new IdentityAccessDecision(ProtocolReason.NONE, grantedLevel, userId);
    }

    /// <summary>
    /// Denies access with the specified <paramref name="reason"/>.
    /// </summary>
    /// <param name="reason">The protocol reason returned to the client (defaults to <see cref="ProtocolReason.FORBIDDEN"/>).</param>
    public static IdentityAccessDecision Deny(ProtocolReason reason = ProtocolReason.FORBIDDEN)
        => new(reason == ProtocolReason.NONE ? ProtocolReason.FORBIDDEN : reason, PermissionLevel.NONE, null);
}

/// <summary>
/// Optional server-side hook (for RBAC engines or databases) that resolves final authorization and connection mapping
/// after <c>Nalix.Identity</c> cryptographically verifies the external identity.
/// </summary>
public interface IIdentityAccessResolver
{
    /// <summary>
    /// Resolves the final <see cref="IdentityAccessDecision"/> for a verified external <paramref name="principal"/>.
    /// </summary>
    /// <param name="connection">The authenticated connection.</param>
    /// <param name="principal">The verified external identity claims.</param>
    /// <param name="configuredLevel">The <see cref="PermissionLevel"/> matched in <see cref="IdentityOptions.AccessBindings"/> or <see cref="IdentityOptions.FallbackLevel"/>, or <see cref="PermissionLevel.NONE"/> if unmatched.</param>
    /// <param name="cancellationToken">A token to cancel asynchronous resolution.</param>
    ValueTask<IdentityAccessDecision> ResolveAsync(
        IConnection connection,
        IdentityPrincipal principal,
        PermissionLevel configuredLevel,
        CancellationToken cancellationToken = default);
}
