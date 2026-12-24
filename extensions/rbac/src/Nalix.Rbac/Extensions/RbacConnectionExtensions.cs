// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Security;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Extensions;

/// <summary>
/// Provides extension methods to read and evaluate the <see cref="RbacPrincipal"/> attached to an <see cref="IConnection"/>.
/// </summary>
public static class RbacConnectionExtensions
{
    private static readonly AttributeKey s_principalSlotKey = AttributeKey.FromName("Nalix.Rbac.PrincipalSlot");

    /// <summary>
    /// Attempts to retrieve the current <see cref="RbacPrincipal"/> attached to <paramref name="connection"/>.
    /// </summary>
    /// <param name="connection">The connection to inspect.</param>
    /// <param name="principal">When this method returns <see langword="true"/>, receives the attached principal.</param>
    /// <returns><see langword="true"/> if an <see cref="RbacPrincipal"/> is attached; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetRbacPrincipal(this IConnection connection, [NotNullWhen(true)] out RbacPrincipal? principal)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.Attributes is { } attrs &&
            attrs.TryGetValue(s_principalSlotKey, out object? raw) &&
            raw is ConnectionRbacSlot slot &&
            slot.ReadPrincipal() is { } current)
        {
            principal = current;
            return true;
        }

        principal = null;
        return false;
    }

    /// <summary>
    /// Evaluates whether the <see cref="RbacPrincipal"/> attached to <paramref name="connection"/> grants <paramref name="grant"/>.
    /// </summary>
    /// <param name="connection">The connection to inspect.</param>
    /// <param name="grant">The permission node to evaluate.</param>
    /// <returns><see langword="true"/> if granted; otherwise, <see langword="false"/>.</returns>
    public static bool HasGrant(this IConnection connection, string grant)
        => connection.TryGetRbacPrincipal(out RbacPrincipal? principal) && principal.HasGrant(grant);

    /// <summary>
    /// Evaluates whether the <see cref="RbacPrincipal"/> attached to <paramref name="connection"/> grants <paramref name="grant"/> without heap allocation.
    /// </summary>
    /// <param name="connection">The connection to inspect.</param>
    /// <param name="grant">The permission node span to evaluate.</param>
    /// <returns><see langword="true"/> if granted; otherwise, <see langword="false"/>.</returns>
    public static bool HasGrant(this IConnection connection, ReadOnlySpan<char> grant)
        => connection.TryGetRbacPrincipal(out RbacPrincipal? principal) && principal.HasGrant(grant);

    /// <summary>
    /// Evaluates whether the <see cref="RbacPrincipal"/> attached to <paramref name="connection"/> holds <paramref name="role"/>.
    /// </summary>
    /// <param name="connection">The connection to inspect.</param>
    /// <param name="role">The role slug to check.</param>
    /// <returns><see langword="true"/> if held; otherwise, <see langword="false"/>.</returns>
    public static bool HasRole(this IConnection connection, string role)
        => connection.TryGetRbacPrincipal(out RbacPrincipal? principal) && principal.HasRole(role);

    /// <summary>
    /// Evaluates whether the <see cref="RbacPrincipal"/> attached to <paramref name="connection"/> holds <paramref name="role"/> without heap allocation.
    /// </summary>
    /// <param name="connection">The connection to inspect.</param>
    /// <param name="role">The role slug span to check.</param>
    /// <returns><see langword="true"/> if held; otherwise, <see langword="false"/>.</returns>
    public static bool HasRole(this IConnection connection, ReadOnlySpan<char> role)
        => connection.TryGetRbacPrincipal(out RbacPrincipal? principal) && principal.HasRole(role);

    /// <summary>
    /// Attempts to retrieve the RBAC scope identifier associated with <paramref name="connection"/>.
    /// </summary>
    /// <param name="connection">The connection to inspect.</param>
    /// <param name="scopeId">Receives the scope identifier, or an empty string if none.</param>
    /// <returns><see langword="true"/> if an <see cref="RbacPrincipal"/> with a non-empty scope is attached; otherwise, <see langword="false"/>.</returns>
    public static bool TryGetRbacScope(this IConnection connection, out string scopeId)
    {
        if (connection.TryGetRbacPrincipal(out RbacPrincipal? principal) &&
            !string.IsNullOrEmpty(principal.ScopeId))
        {
            scopeId = principal.ScopeId;
            return true;
        }

        scopeId = string.Empty;
        return false;
    }

    internal static bool TrySetPrincipalMonotonic(this IConnection connection, RbacPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(principal);

        ConnectionRbacSlot slot = GET_OR_CREATE_SLOT(connection);
        return slot.TrySet(connection, principal);
    }

    internal static bool TryClearPrincipalMonotonic(this IConnection connection, ulong clearEpoch)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.Attributes is not { } attrs ||
            !attrs.TryGetValue(s_principalSlotKey, out object? raw) ||
            raw is not ConnectionRbacSlot slot)
        {
            return false;
        }

        return slot.TryClear(connection, clearEpoch);
    }

    private static ConnectionRbacSlot GET_OR_CREATE_SLOT(IConnection connection)
    {
        if (connection.Attributes is not { } attrs)
        {
            throw new InvalidOperationException("Connection.Attributes is required to store an RbacPrincipal.");
        }

        if (attrs.TryGetValue(s_principalSlotKey, out object? raw) && raw is ConnectionRbacSlot existing)
        {
            return existing;
        }

        ConnectionRbacSlot created = new();
        if (attrs.TryAdd(s_principalSlotKey, created))
        {
            return created;
        }

        return attrs.TryGetValue(s_principalSlotKey, out raw) && raw is ConnectionRbacSlot winner
            ? winner
            : created;
    }

    private sealed class ConnectionRbacSlot
    {
        private RbacPrincipal? _principal;
        private ulong _lastEpoch;
        private readonly Lock _gate = new();

        public RbacPrincipal? ReadPrincipal() => Volatile.Read(ref _principal);

        public bool TrySet(IConnection connection, RbacPrincipal candidate)
        {
            lock (_gate)
            {
                if (candidate.Epoch <= _lastEpoch)
                {
                    return false;
                }

                _lastEpoch = candidate.Epoch;
                Volatile.Write(ref _principal, candidate);
                connection.Level = candidate.Level;
                return true;
            }
        }

        public bool TryClear(IConnection connection, ulong clearEpoch)
        {
            lock (_gate)
            {
                if (clearEpoch <= _lastEpoch)
                {
                    return false;
                }

                _lastEpoch = clearEpoch;
                Volatile.Write(ref _principal, null);
                connection.Level = connection.Secret.IsZero ? PermissionLevel.NONE : PermissionLevel.ESTABLISHED;
                return true;
            }
        }
    }
}
