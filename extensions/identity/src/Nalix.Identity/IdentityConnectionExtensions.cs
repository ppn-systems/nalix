// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;

namespace Nalix.Identity;

/// <summary>
/// Provides extension methods to read the verified external identity attached to an <see cref="IConnection"/>.
/// </summary>
public static class IdentityConnectionExtensions
{
    private static readonly AttributeKey s_identityKey = AttributeKey.FromName("Nalix.Identity.Principal");

    /// <summary>
    /// Attempts to retrieve the <see cref="VerifiedIdentity"/> authenticated on <paramref name="connection"/>.
    /// </summary>
    /// <param name="connection">The connection to inspect.</param>
    /// <param name="identity">When this method returns <see langword="true"/>, receives the verified identity.</param>
    /// <returns><see langword="true"/> if an external identity has been authenticated on the connection; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetIdentity(this IConnection connection, [NotNullWhen(true)] out VerifiedIdentity? identity)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.Attributes is { } attrs &&
            attrs.TryGetValue(s_identityKey, out object? raw) &&
            raw is VerifiedIdentity verified)
        {
            identity = verified;
            return true;
        }

        identity = null;
        return false;
    }

    internal static void SetIdentity(this IConnection connection, VerifiedIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(identity);

        if (connection.Attributes is { } attrs)
        {
            attrs[s_identityKey] = identity;
        }
    }
}
