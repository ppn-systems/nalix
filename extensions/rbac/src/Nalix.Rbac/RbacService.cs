// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.Pooling;
using Nalix.Framework.Injection;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Extensions;
using Nalix.Rbac.Internal;
using Nalix.Rbac.Options;
using Nalix.Rbac.Roles;
using Nalix.Runtime.Extensions;

namespace Nalix.Rbac;

/// <summary>
/// Default thread-safe, Native AOT-compatible implementation of <see cref="IRbacService"/>.
/// </summary>
public sealed class RbacService : IRbacService
{
    private readonly RbacOptions _options;
    private readonly ConcurrentDictionary<string, RevocationEntry> _revokedSubjectEpochs = new(StringComparer.OrdinalIgnoreCase);

    private ulong _epochCounter;
    private ulong _catalogEpoch = 1;
    private RbacCatalog _catalog;
    private SubjectBindingPolicy _bindingPolicy;

    /// <summary>
    /// Initializes a new instance of the <see cref="RbacService"/> class.
    /// </summary>
    /// <param name="options">The validated RBAC configuration options.</param>
    public RbacService(RbacOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        this.TimeProvider = options.TimeProvider ?? TimeProvider.System;
        _catalog = options.BuildCatalog(_catalogEpoch);
        _bindingPolicy = SubjectBindingPolicy.Build(options.Bindings, _catalog);
    }

    /// <summary>
    /// Gets the <see cref="System.TimeProvider"/> used for evaluating time-boxed role assignments.
    /// </summary>
    public TimeProvider TimeProvider { get; }

    /// <inheritdoc/>
    public RbacCatalog CurrentCatalog => Volatile.Read(ref _catalog);

    internal int ActiveBindingCount => Volatile.Read(ref _bindingPolicy).TotalBindingCount;

    internal int RevokedSubjectCount => _revokedSubjectEpochs.Count;

    /// <inheritdoc/>
    public ulong NextEpoch() => Interlocked.Increment(ref _epochCounter);

    /// <inheritdoc/>
    public bool IsPrincipalRevoked(RbacPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        if (!_revokedSubjectEpochs.TryGetValue(principal.SubjectId, out RevocationEntry entry))
        {
            return false;
        }

        long nowTicks = this.TimeProvider.GetUtcNow().UtcTicks;
        if (nowTicks >= entry.ExpiresAtUtcTicks)
        {
            _ = _revokedSubjectEpochs.TryRemove(new KeyValuePair<string, RevocationEntry>(principal.SubjectId, entry));
            return false;
        }

        return principal.Epoch <= entry.Epoch;
    }

    /// <inheritdoc/>
    public bool TryAssign(
        IConnection connection,
        string subjectId,
        ReadOnlySpan<RoleAssignment> assignments,
        string scopeId,
        out RbacPrincipal? principal)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);

        RbacCatalog catalog = this.CurrentCatalog;
        ulong epoch = this.NextEpoch();
        RbacPrincipal? compiled = catalog.CompilePrincipal(
            subjectId,
            assignments,
            this.TimeProvider.GetUtcNow(),
            epoch,
            scopeId);

        if (compiled is null || this.IsPrincipalRevoked(compiled))
        {
            principal = null;
            return false;
        }

        if (!connection.TrySetPrincipalMonotonic(compiled))
        {
            if (connection.TryGetRbacPrincipal(out RbacPrincipal? existing) && !this.IsPrincipalRevoked(existing))
            {
                principal = existing;
                return true;
            }

            principal = null;
            return false;
        }

        principal = compiled;
        return true;
    }

    /// <inheritdoc/>
    public async ValueTask<RbacPrincipal?> AssignAsync(
        IConnection connection,
        string subjectId,
        IReadOnlyList<RoleAssignment> assignments,
        string scopeId = "",
        bool mapUserGroup = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentNullException.ThrowIfNull(assignments);

        RoleAssignment[] array = assignments as RoleAssignment[] ?? [.. assignments];
        if (!this.TryAssign(connection, subjectId, array, scopeId, out RbacPrincipal? principal) || principal is null)
        {
            return null;
        }

        if (mapUserGroup && InstanceManager.Instance.GetExistingInstance<IConnectionGroupRegistry>() is { } groups)
        {
            await groups.MapToUserAsync(principal.SubjectId, connection, cancellationToken).ConfigureAwait(false);
        }
        else if (_options.SetConnectionUserId)
        {
            connection.UserId = principal.SubjectId;
        }

        return principal;
    }

    /// <inheritdoc/>
    public async ValueTask<(RbacPrincipal? Principal, ProtocolReason DenyReason)> ResolveAndAssignAsync(
        IConnection connection,
        string subjectId,
        string scopeId = "",
        string? providerSubjectKey = null,
        bool mapUserGroup = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);

        RbacCatalog catalog = this.CurrentCatalog;
        IRbacPrincipalResolver? resolver = this.ResolvePrincipalResolver();
        if (resolver is not null)
        {
            RbacResolutionResult resolution = await resolver
                .ResolveAsync(connection, subjectId, scopeId, catalog, cancellationToken)
                .ConfigureAwait(false);

            if (!resolution.IsAllowed)
            {
                return (null, resolution.Reason);
            }

            string targetSubject = string.IsNullOrWhiteSpace(resolution.SubjectId) ? subjectId.Trim() : resolution.SubjectId.Trim();
            string targetScope = string.IsNullOrWhiteSpace(resolution.ScopeId) ? scopeId : resolution.ScopeId.Trim();
            RbacPrincipal? resolvedPrincipal = await this.AssignAsync(
                connection,
                targetSubject,
                resolution.Assignments,
                targetScope,
                mapUserGroup,
                cancellationToken).ConfigureAwait(false);

            return resolvedPrincipal is null
                ? (null, ProtocolReason.FORBIDDEN)
                : (resolvedPrincipal, ProtocolReason.NONE);
        }

        SubjectBindingPolicy bindings = Volatile.Read(ref _bindingPolicy);
        if (!bindings.TryResolve(subjectId, providerSubjectKey, out ImmutableArray<RoleAssignment> staticAssignments) ||
            staticAssignments.IsEmpty)
        {
            return (null, ProtocolReason.FORBIDDEN);
        }

        if (!this.TryAssign(connection, subjectId, staticAssignments.AsSpan(), scopeId, out RbacPrincipal? assigned) ||
            assigned is null)
        {
            return (null, ProtocolReason.FORBIDDEN);
        }

        if (mapUserGroup && InstanceManager.Instance.GetExistingInstance<IConnectionGroupRegistry>() is { } groups)
        {
            await groups.MapToUserAsync(assigned.SubjectId, connection, cancellationToken).ConfigureAwait(false);
        }
        else if (_options.SetConnectionUserId)
        {
            connection.UserId = assigned.SubjectId;
        }

        return (assigned, ProtocolReason.NONE);
    }

    /// <inheritdoc/>
    public async ValueTask<int> RefreshSubjectAsync(
        string subjectId,
        string scopeId = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);

        IConnectionHub? hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
        if (hub is null)
        {
            return 0;
        }

        string normalizedSubject = subjectId.Trim();
        string normalizedScope = scopeId?.Trim() ?? string.Empty;
        IReadOnlyCollection<IConnection> connections = hub.ListConnections();
        int updated = 0;

        foreach (IConnection connection in connections)
        {
            if (connection.IsDisposed ||
                !connection.TryGetRbacPrincipal(out RbacPrincipal? current) ||
                !string.Equals(current.SubjectId, normalizedSubject, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (normalizedScope.Length > 0 &&
                !string.Equals(current.ScopeId, normalizedScope, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (RbacPrincipal? refreshed, ProtocolReason _) = await this.ResolveAndAssignAsync(
                connection,
                current.SubjectId,
                current.ScopeId,
                providerSubjectKey: null,
                mapUserGroup: false,
                cancellationToken).ConfigureAwait(false);

            if (refreshed is not null)
            {
                updated++;
                if (_options.AutoPushSyncOnChange)
                {
                    await PUSH_SNAPSHOT_ASYNC(connection, refreshed, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                ulong clearEpoch = this.NextEpoch();
                if (connection.TryClearPrincipalMonotonic(clearEpoch))
                {
                    updated++;
                    if (_options.AutoPushSyncOnChange)
                    {
                        await PUSH_FAILURE_ASYNC(connection, ProtocolReason.FORBIDDEN, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        return updated;
    }

    /// <inheritdoc/>
    public async ValueTask<int> RevokeSubjectAsync(
        string subjectId,
        bool? disconnect = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);

        string normalizedSubject = subjectId.Trim();
        ulong revokeEpoch = this.NextEpoch();
        long nowTicks = this.TimeProvider.GetUtcNow().UtcTicks;
        long expiresAtTicks = nowTicks + _options.RevocationRetention.Ticks;
        RevocationEntry newEntry = new(revokeEpoch, expiresAtTicks);

        _ = _revokedSubjectEpochs.AddOrUpdate(
            normalizedSubject,
            newEntry,
            static (_, existing) => existing);

        while (_revokedSubjectEpochs.TryGetValue(normalizedSubject, out RevocationEntry current) &&
               (current.Epoch < revokeEpoch || current.ExpiresAtUtcTicks < expiresAtTicks))
        {
            RevocationEntry merged = new(
                Math.Max(current.Epoch, revokeEpoch),
                Math.Max(current.ExpiresAtUtcTicks, expiresAtTicks));
            if (_revokedSubjectEpochs.TryUpdate(normalizedSubject, merged, current))
            {
                break;
            }
        }

        if (_revokedSubjectEpochs.Count > _options.MaxTrackedRevocations)
        {
            this.TRIM_REVOCATIONS(nowTicks);
        }

        IConnectionHub? hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
        if (hub is null)
        {
            return 0;
        }

        bool shouldDisconnect = disconnect ?? _options.DisconnectOnRevoke;
        IReadOnlyCollection<IConnection> connections = hub.ListConnections();
        int affected = 0;

        foreach (IConnection connection in connections)
        {
            if (connection.IsDisposed ||
                !connection.TryGetRbacPrincipal(out RbacPrincipal? principal) ||
                !string.Equals(principal.SubjectId, normalizedSubject, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (connection.TryClearPrincipalMonotonic(revokeEpoch))
            {
                affected++;
                try
                {
                    if (_options.AutoPushSyncOnChange)
                    {
                        await PUSH_FAILURE_ASYNC(connection, ProtocolReason.TOKEN_REVOKED, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (shouldDisconnect)
                    {
                        connection.Disconnect("RBAC authorization revoked.");
                    }
                }
            }
        }

        return affected;
    }

    /// <inheritdoc/>
    public async ValueTask<int> ReloadCatalogAsync(
        RbacCatalog? replacementCatalog = null,
        CancellationToken cancellationToken = default)
    {
        ulong nextCatalogEpoch = Interlocked.Increment(ref _catalogEpoch);
        RbacCatalog nextCatalog = replacementCatalog ?? _options.BuildCatalog(nextCatalogEpoch);
        SubjectBindingPolicy nextBindings = SubjectBindingPolicy.Build(_options.Bindings, nextCatalog);

        Volatile.Write(ref _catalog, nextCatalog);
        Volatile.Write(ref _bindingPolicy, nextBindings);

        IConnectionHub? hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
        if (hub is null)
        {
            return 0;
        }

        IReadOnlyCollection<IConnection> connections = hub.ListConnections();
        int updated = 0;

        foreach (IConnection connection in connections)
        {
            if (connection.IsDisposed ||
                !connection.TryGetRbacPrincipal(out RbacPrincipal? current))
            {
                continue;
            }

            if (this.IsPrincipalRevoked(current))
            {
                continue;
            }

            if (this.TryAssign(connection, current.SubjectId, current.Assignments.AsSpan(), current.ScopeId, out RbacPrincipal? recompiled) &&
                recompiled is not null)
            {
                updated++;
                if (_options.AutoPushSyncOnChange)
                {
                    await PUSH_SNAPSHOT_ASYNC(connection, recompiled, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                ulong clearEpoch = this.NextEpoch();
                if (connection.TryClearPrincipalMonotonic(clearEpoch))
                {
                    updated++;
                    if (_options.AutoPushSyncOnChange)
                    {
                        await PUSH_FAILURE_ASYNC(connection, ProtocolReason.FORBIDDEN, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        return updated;
    }

    /// <inheritdoc/>
    public ValueTask PushSyncAsync(
        IConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (connection.IsDisposed)
        {
            return default;
        }

        if (connection.TryGetRbacPrincipal(out RbacPrincipal? principal))
        {
            if (this.IsPrincipalRevoked(principal))
            {
                _ = connection.TryClearPrincipalMonotonic(this.NextEpoch());
                return PUSH_FAILURE_ASYNC(connection, ProtocolReason.TOKEN_REVOKED, cancellationToken);
            }

            return PUSH_SNAPSHOT_ASYNC(connection, principal, cancellationToken);
        }

        return PUSH_FAILURE_ASYNC(connection, ProtocolReason.UNAUTHENTICATED, cancellationToken);
    }

    internal RbacPrincipal? RefreshExpiredPrincipal(IConnection connection, RbacPrincipal current)
    {
        ulong nextEpoch = this.NextEpoch();
        RbacPrincipal? recompiled = this.CurrentCatalog.CompilePrincipal(
            current.SubjectId,
            current.Assignments.AsSpan(),
            this.TimeProvider.GetUtcNow(),
            nextEpoch,
            current.ScopeId);

        if (recompiled is not null)
        {
            _ = connection.TrySetPrincipalMonotonic(recompiled);
            return recompiled;
        }

        _ = connection.TryClearPrincipalMonotonic(nextEpoch);
        return null;
    }

    private IRbacPrincipalResolver? ResolvePrincipalResolver()
        => _options.PrincipalResolver ?? InstanceManager.Instance.GetExistingInstance<IRbacPrincipalResolver>();

    private void TRIM_REVOCATIONS(long nowTicks)
    {
        foreach (KeyValuePair<string, RevocationEntry> item in _revokedSubjectEpochs)
        {
            if (nowTicks >= item.Value.ExpiresAtUtcTicks)
            {
                _ = _revokedSubjectEpochs.TryRemove(item);
            }
        }

        int overflow = _revokedSubjectEpochs.Count - _options.MaxTrackedRevocations;
        if (overflow <= 0)
        {
            return;
        }

        foreach (KeyValuePair<string, RevocationEntry> item in _revokedSubjectEpochs.OrderBy(static kv => kv.Value.Epoch))
        {
            if (overflow <= 0)
            {
                break;
            }

            if (_revokedSubjectEpochs.TryRemove(item))
            {
                overflow--;
            }
        }
    }

    private static async ValueTask PUSH_SNAPSHOT_ASYNC(
        IConnection connection,
        RbacPrincipal principal,
        CancellationToken cancellationToken)
    {
        using PacketScope<RbacSync> scope = PacketFactory<RbacSync>.Acquire();
        principal.PopulateSyncPacket(scope.Value);

        try
        {
            await connection.SendAsync(scope.Value, enableEncrypt: !connection.Secret.IsZero, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) || ex is ObjectDisposedException)
        {
            // Ignore disconnected/disposed peer sockets during fan-out pushes so remaining connections still update.
        }
    }

    private static async ValueTask PUSH_FAILURE_ASYNC(
        IConnection connection,
        ProtocolReason reason,
        CancellationToken cancellationToken)
    {
        using PacketScope<RbacSync> scope = PacketFactory<RbacSync>.Acquire();
        scope.Value.InitializeFailure(reason);

        try
        {
            await connection.SendAsync(scope.Value, enableEncrypt: !connection.Secret.IsZero, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) || ex is ObjectDisposedException)
        {
            // Ignore disconnected/disposed peer sockets during fan-out pushes so remaining connections still update.
        }
    }

    private readonly record struct RevocationEntry(ulong Epoch, long ExpiresAtUtcTicks);
}
