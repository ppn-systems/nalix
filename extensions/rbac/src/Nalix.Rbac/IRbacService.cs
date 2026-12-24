// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Options;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac;

/// <summary>
/// Provides runtime RBAC principal assignment, revocation, catalog hot-reload, and live connection synchronization.
/// </summary>
public interface IRbacService
{
    /// <summary>
    /// Gets the active compiled <see cref="RbacCatalog"/>.
    /// </summary>
    RbacCatalog CurrentCatalog { get; }

    /// <summary>
    /// Allocates the next strictly monotonic RBAC epoch.
    /// </summary>
    ulong NextEpoch();

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="principal"/> has been invalidated by a subject revocation
    /// issued at or after <paramref name="principal"/>'s epoch.
    /// </summary>
    /// <param name="principal">The principal to check.</param>
    bool IsPrincipalRevoked(RbacPrincipal principal);

    /// <summary>
    /// Compiles and atomically attaches an <see cref="RbacPrincipal"/> to <paramref name="connection"/> synchronously
    /// without mutating <see cref="Nalix.Abstractions.Networking.IConnectionGroupRegistry"/>.
    /// </summary>
    /// <param name="connection">The target connection.</param>
    /// <param name="subjectId">The authenticated subject identifier.</param>
    /// <param name="assignments">The role assignments to compile.</param>
    /// <param name="scopeId">Optional scope identifier.</param>
    /// <param name="principal">Receives the compiled principal when successful.</param>
    /// <returns><see langword="true"/> if at least one live valid role was assigned; otherwise, <see langword="false"/>.</returns>
    bool TryAssign(
        IConnection connection,
        string subjectId,
        ReadOnlySpan<RoleAssignment> assignments,
        string scopeId,
        out RbacPrincipal? principal);

    /// <summary>
    /// Compiles and attaches an <see cref="RbacPrincipal"/> to <paramref name="connection"/>, updates
    /// <see cref="IConnection.Level"/> and <see cref="IConnection.UserId"/>, and optionally maps the user group.
    /// </summary>
    /// <param name="connection">The target connection.</param>
    /// <param name="subjectId">The authenticated subject identifier.</param>
    /// <param name="assignments">The role assignments to compile.</param>
    /// <param name="scopeId">Optional scope identifier.</param>
    /// <param name="mapUserGroup">Whether to update <see cref="IConnectionGroupRegistry"/> when present.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The assigned <see cref="RbacPrincipal"/>, or <see langword="null"/> if no live valid role matched.</returns>
    ValueTask<RbacPrincipal?> AssignAsync(
        IConnection connection,
        string subjectId,
        IReadOnlyList<RoleAssignment> assignments,
        string scopeId = "",
        bool mapUserGroup = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves role assignments via the configured <see cref="IRbacPrincipalResolver"/> or static bindings
    /// and assigns the resulting <see cref="RbacPrincipal"/> to <paramref name="connection"/>.
    /// </summary>
    /// <param name="connection">The target connection.</param>
    /// <param name="subjectId">The authenticated subject identifier.</param>
    /// <param name="scopeId">Optional scope identifier.</param>
    /// <param name="providerSubjectKey">Optional provider-qualified key (for example <c>google:123456</c>) checked first in bindings.</param>
    /// <param name="mapUserGroup">Whether to update <see cref="IConnectionGroupRegistry"/> when present.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The assigned principal or a protocol denial reason.</returns>
    ValueTask<(RbacPrincipal? Principal, ProtocolReason DenyReason)> ResolveAndAssignAsync(
        IConnection connection,
        string subjectId,
        string scopeId = "",
        string? providerSubjectKey = null,
        bool mapUserGroup = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-resolves and refreshes the active <see cref="RbacPrincipal"/> and <see cref="IConnection.Level"/>
    /// across all live connections belonging to <paramref name="subjectId"/>.
    /// </summary>
    /// <param name="subjectId">The subject identifier to refresh.</param>
    /// <param name="scopeId">Optional scope filter; empty refreshes all scopes for the subject.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of live connections updated.</returns>
    ValueTask<int> RefreshSubjectAsync(
        string subjectId,
        string scopeId = "",
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes RBAC authorization for <paramref name="subjectId"/> across all live connections and future session resumes.
    /// </summary>
    /// <param name="subjectId">The subject identifier to revoke.</param>
    /// <param name="disconnect">Optional override for disconnecting live sockets (defaults to <see cref="RbacOptions.DisconnectOnRevoke"/>).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of live connections affected.</returns>
    ValueTask<int> RevokeSubjectAsync(
        string subjectId,
        bool? disconnect = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Hot-reloads the role catalog and re-evaluates all currently connected principals.
    /// </summary>
    /// <param name="replacementCatalog">Optional pre-compiled replacement catalog; when <see langword="null"/>, recompiles from configured options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of live connections updated.</returns>
    ValueTask<int> ReloadCatalogAsync(
        RbacCatalog? replacementCatalog = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes the connection's current effective <see cref="RbacSync"/> snapshot (or <c>UNAUTHENTICATED</c> failure)
    /// to the peer over the connection transport.
    /// </summary>
    /// <param name="connection">The target connection.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask PushSyncAsync(
        IConnection connection,
        CancellationToken cancellationToken = default);
}
