// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Rbac.Contracts;
using Nalix.Rbac.Middleware;

namespace Nalix.Rbac.Attributes;

/// <summary>
/// Declares the fine-grained RBAC permission grant(s) required to invoke a packet handler method.
/// Enforced on the inbound dispatch path by <see cref="RbacMiddleware"/> using AOT-safe source-generated metadata.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class PacketGrantAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PacketGrantAttribute"/> class requiring a single permission grant.
    /// </summary>
    /// <param name="grant">The required permission grant node (for example <c>metrics.read</c>).</param>
    public PacketGrantAttribute(string grant)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(grant);
        this.Grants = [grant];
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PacketGrantAttribute"/> class requiring one or more permission grants.
    /// </summary>
    /// <param name="grants">The required permission grant nodes.</param>
    public PacketGrantAttribute(params string[] grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        if (grants.Length == 0)
        {
            throw new ArgumentException("At least one grant is required.", nameof(grants));
        }

        this.Grants = grants;
    }

    /// <summary>
    /// Gets the required permission grant nodes.
    /// </summary>
    public string[] Grants { get; }

    /// <summary>
    /// Gets or sets how multiple grants in <see cref="Grants"/> are evaluated. Defaults to <see cref="GrantMatch.All"/>.
    /// </summary>
    public GrantMatch Mode { get; set; } = GrantMatch.All;
}
