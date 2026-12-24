// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac;

/// <summary>
/// Represents the result returned by an <see cref="IRbacPrincipalResolver"/>.
/// </summary>
public readonly struct RbacResolutionResult
{
    private RbacResolutionResult(
        ProtocolReason reason,
        IReadOnlyList<RoleAssignment>? assignments,
        string? subjectId,
        string? scopeId)
    {
        this.Reason = reason;
        this.Assignments = assignments ?? [];
        this.SubjectId = subjectId;
        this.ScopeId = scopeId;
    }

    /// <summary>
    /// Gets the denial reason, or <see cref="ProtocolReason.NONE"/> when resolved successfully.
    /// </summary>
    public ProtocolReason Reason { get; }

    /// <summary>
    /// Gets the resolved role assignments.
    /// </summary>
    public IReadOnlyList<RoleAssignment> Assignments { get; }

    /// <summary>
    /// Gets an optional normalized subject identifier override.
    /// </summary>
    public string? SubjectId { get; }

    /// <summary>
    /// Gets an optional scope identifier override.
    /// </summary>
    public string? ScopeId { get; }

    /// <summary>
    /// Gets a value indicating whether resolution succeeded with at least one role assignment.
    /// </summary>
    public bool IsAllowed => this.Reason == ProtocolReason.NONE && this.Assignments.Count > 0;

    /// <summary>
    /// Creates a successful resolution result with the given <paramref name="assignments"/>.
    /// </summary>
    /// <param name="assignments">One or more role assignments.</param>
    /// <param name="subjectId">Optional normalized subject identifier override.</param>
    /// <param name="scopeId">Optional scope identifier override.</param>
    public static RbacResolutionResult Allow(
        IReadOnlyList<RoleAssignment> assignments,
        string? subjectId = null,
        string? scopeId = null)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        if (assignments.Count == 0)
        {
            throw new ArgumentException("At least one RoleAssignment is required.", nameof(assignments));
        }

        return new RbacResolutionResult(ProtocolReason.NONE, assignments, subjectId, scopeId);
    }

    /// <summary>
    /// Creates a denied resolution result with the specified <paramref name="reason"/>.
    /// </summary>
    /// <param name="reason">The denial reason (defaults to <see cref="ProtocolReason.FORBIDDEN"/>).</param>
    public static RbacResolutionResult Deny(ProtocolReason reason = ProtocolReason.FORBIDDEN)
        => new(reason == ProtocolReason.NONE ? ProtocolReason.FORBIDDEN : reason, null, null, null);
}

/// <summary>
/// Resolves dynamic RBAC role assignments for a subject (for example from PostgreSQL, SQLite, or an external service).
/// </summary>
public interface IRbacPrincipalResolver
{
    /// <summary>
    /// Resolves role assignments for <paramref name="subjectId"/> on <paramref name="connection"/>.
    /// </summary>
    /// <param name="connection">The connection being authorized.</param>
    /// <param name="subjectId">The authenticated subject identifier.</param>
    /// <param name="scopeId">Optional tenant/organization/world scope identifier.</param>
    /// <param name="catalog">The current compiled <see cref="RbacCatalog"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The authorization resolution result.</returns>
    ValueTask<RbacResolutionResult> ResolveAsync(
        IConnection connection,
        string subjectId,
        string scopeId,
        RbacCatalog catalog,
        CancellationToken cancellationToken = default);
}
