// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Security;
using Nalix.Identity.Contracts;

namespace Nalix.Identity;

/// <summary>
/// Represents the verified external identity attached to an authenticated connection.
/// </summary>
public sealed class VerifiedIdentity
{
    /// <summary>
    /// Initializes a new instance of the <see cref="VerifiedIdentity"/> class.
    /// </summary>
    /// <param name="email">The normalized verified email address.</param>
    /// <param name="provider">The external identity provider that authenticated the user.</param>
    /// <param name="grantedLevel">The permission level granted to the connection.</param>
    /// <param name="authenticatedAtUtc">The UTC timestamp when authentication succeeded.</param>
    /// <param name="subject">The immutable OIDC <c>sub</c> identifier when available, or an empty string.</param>
    public VerifiedIdentity(
        string email,
        IdentityProvider provider,
        PermissionLevel grantedLevel,
        DateTimeOffset authenticatedAtUtc,
        string subject = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);

        this.Email = email;
        this.Provider = provider;
        this.GrantedLevel = grantedLevel;
        this.AuthenticatedAtUtc = authenticatedAtUtc;
        this.Subject = subject ?? string.Empty;
    }

    /// <summary>
    /// Gets the normalized verified email address.
    /// </summary>
    public string Email { get; }

    /// <summary>
    /// Gets the external identity provider that authenticated the user.
    /// </summary>
    public IdentityProvider Provider { get; }

    /// <summary>
    /// Gets the permission level granted to the connection.
    /// </summary>
    public PermissionLevel GrantedLevel { get; }

    /// <summary>
    /// Gets the UTC timestamp when authentication succeeded.
    /// </summary>
    public DateTimeOffset AuthenticatedAtUtc { get; }

    /// <summary>
    /// Gets the immutable OIDC <c>sub</c> identifier when provided by the issuer, or an empty string.
    /// </summary>
    public string Subject { get; }
}
