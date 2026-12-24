// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Rbac.Contracts;
using Nalix.Rbac.Middleware;

namespace Nalix.Rbac.Attributes;

/// <summary>
/// Declares the RBAC role(s) required to invoke a packet handler method.
/// Enforced on the inbound dispatch path by <see cref="RbacMiddleware"/> using AOT-safe source-generated metadata.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class PacketRoleAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PacketRoleAttribute"/> class requiring a single role.
    /// </summary>
    /// <param name="role">The required canonical role slug.</param>
    public PacketRoleAttribute(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        this.Roles = [role];
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PacketRoleAttribute"/> class requiring one or more roles.
    /// </summary>
    /// <param name="roles">The required role slugs.</param>
    public PacketRoleAttribute(params string[] roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (roles.Length == 0)
        {
            throw new ArgumentException("At least one role is required.", nameof(roles));
        }

        this.Roles = roles;
    }

    /// <summary>
    /// Gets the required role slugs.
    /// </summary>
    public string[] Roles { get; }

    /// <summary>
    /// Gets or sets how multiple roles in <see cref="Roles"/> are evaluated. Defaults to <see cref="GrantMatch.Any"/>.
    /// </summary>
    public GrantMatch Mode { get; set; } = GrantMatch.Any;
}
