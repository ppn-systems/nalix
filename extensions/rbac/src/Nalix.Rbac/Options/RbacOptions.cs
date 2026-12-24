// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Security;
using Nalix.Abstractions.Validation;
using Nalix.Environment.Configuration.Binding;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Internal;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Options;

/// <summary>
/// Configuration options for <see cref="RbacApplicationBuilderExtensions.UseRbac(Nalix.Hosting.INetworkApplicationBuilder)"/>.
/// Binds from the <c>[Rbac]</c> section of Nalix's standard INI configuration file.
/// </summary>
[IniComment("Role-based access control configuration — INI/JSON role catalog, subject bindings, and runtime enforcement")]
public sealed partial class RbacOptions : ConfigurationLoader, IValidatableConfiguration
{
    /// <summary>
    /// Gets or sets the semicolon-separated INI role definitions
    /// (for example <c>observer:level=OBSERVER,priority=10,grants=metrics.read|logs.read; admin:level=OWNER,priority=255,inherits=observer,grants=*</c>).
    /// </summary>
    [IniComment("Semicolon-separated role definitions: slug:level=USER,priority=0,inherits=p1|p2,grants=g1|g2|!deny")]
    public string Roles { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional path to a JSON role catalog file (Native AOT-safe <see cref="System.Text.Json.JsonDocument"/> format).
    /// </summary>
    [IniComment("Optional path to a JSON role catalog file (e.g. config/roles.json)")]
    public string RolesJsonPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the semicolon- or comma-separated subject-to-role bindings
    /// (for example <c>admin@company.com=admin; @company.com=observer|operator</c>).
    /// </summary>
    [IniComment("Semicolon- or comma-separated subject=role1|role2 bindings (supports @domain and provider:sub)")]
    public string Bindings { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the pipe-, semicolon-, or comma-separated fallback role slugs assigned to authenticated subjects
    /// not explicitly matched by <see cref="Bindings"/>. Empty means fail-closed (<c>FORBIDDEN</c>).
    /// </summary>
    [IniComment("Fallback role slugs for subjects not in Bindings (empty = fail-closed FORBIDDEN; e.g. player)")]
    public string FallbackRoles { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the semicolon-, comma-, or pipe-separated permission nodes or <c>prefix.*</c> patterns
    /// withheld from <c>*</c> and <c>prefix.*</c> wildcard grants unless granted explicitly.
    /// </summary>
    [IniComment("Sensitive permission nodes/patterns withheld from wildcards unless granted explicitly")]
    public string ExplicitOnlyGrants { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the <c>RBAC_SYNC</c> query endpoint is mapped automatically. Defaults to <see langword="true"/>.
    /// </summary>
    [IniComment("If true, maps the RBAC_SYNC query handler for clients to fetch effective roles/grants (default: true)")]
    public bool EnableSyncEndpoint { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether live <see cref="RbacSync"/> snapshots are pushed to connected peers
    /// when their roles are refreshed or the catalog reloads. Defaults to <see langword="false"/>.
    /// </summary>
    [IniComment("If true, pushes RBAC_SYNC snapshots to live connections upon role refresh or catalog reload (default: false)")]
    public bool AutoPushSyncOnChange { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether revoking a subject disconnects its active sockets immediately by default.
    /// </summary>
    [IniComment("If true, RevokeSubjectAsync disconnects live sockets by default (default: false)")]
    public bool DisconnectOnRevoke { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="IRbacService.AssignAsync"/> populates
    /// <see cref="Nalix.Abstractions.Networking.IConnection.UserId"/> when no group registry handles it. Defaults to <see langword="true"/>.
    /// </summary>
    [IniComment("If true, populates IConnection.UserId when assigning an RbacPrincipal (default: true)")]
    public bool SetConnectionUserId { get; set; } = true;

    /// <summary>
    /// Gets or sets the cooldown in milliseconds between outbound <c>FAIL</c> directives per connection.
    /// Set to <c>0</c> to disable throttling. Defaults to <c>100</c>.
    /// </summary>
    [IniComment("Cooldown in milliseconds between outbound FAIL directives per connection (default: 100; 0 = disabled)")]
    [ValueRange(0, 60000)]
    public int DenyDirectiveCooldownMs { get; set; } = 100;

    /// <summary>
    /// Gets or sets the maximum number of revoked subject entries retained in memory for session-resume protection. Defaults to <c>65536</c>.
    /// </summary>
    [IniComment("Maximum tracked revoked subjects retained for session-resume protection (default: 65536)")]
    [ValueRange(64, 1048576)]
    public int MaxTrackedRevocations { get; set; } = 65536;

    /// <summary>
    /// Gets or sets how long a subject revocation entry is retained for session-resume protection. Defaults to 24 hours.
    /// </summary>
    [IniComment("Retention duration for subject revocation entries (default: 1.00:00:00)")]
    [DurationRange("00:01:00", "30.00:00:00")]
    public TimeSpan RevocationRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets or sets an optional <see cref="IRbacPrincipalResolver"/> for database or tenant-backed role resolution.
    /// </summary>
    [ConfiguredIgnore("Runtime dynamic role resolver override")]
    public IRbacPrincipalResolver? PrincipalResolver { get; set; }

    /// <summary>
    /// Gets or sets the <see cref="System.TimeProvider"/> used for checking time-boxed <see cref="RoleAssignment"/> expirations.
    /// </summary>
    [ConfiguredIgnore("Runtime clock override for deterministic expiration testing")]
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Appends a role definition to <see cref="Roles"/>.
    /// </summary>
    /// <param name="slug">The unique role slug.</param>
    /// <param name="level">The coarse Nalix transport <see cref="PermissionLevel"/>.</param>
    /// <param name="priority">The numeric authority priority rank.</param>
    /// <param name="grants">Grant/deny rules for the role.</param>
    /// <param name="inherits">Optional parent role slugs.</param>
    /// <returns>This <see cref="RbacOptions"/> instance for chaining.</returns>
    public RbacOptions DefineRole(
        string slug,
        PermissionLevel level = PermissionLevel.USER,
        short priority = 0,
        IEnumerable<string>? grants = null,
        IEnumerable<string>? inherits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slug);
        if (level == PermissionLevel.NONE || !Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "A defined non-NONE PermissionLevel is required.");
        }

        string normalizedSlug = slug.Trim().ToLowerInvariant();
        List<string> attrs =
        [
            $"level={level}",
            $"priority={priority.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        ];

        if (inherits is not null)
        {
            string joinedInherits = string.Join("|", inherits.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()));
            if (joinedInherits.Length > 0)
            {
                attrs.Add($"inherits={joinedInherits}");
            }
        }

        if (grants is not null)
        {
            string joinedGrants = string.Join("|", grants.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()));
            if (joinedGrants.Length > 0)
            {
                attrs.Add($"grants={joinedGrants}");
            }
        }

        string entry = $"{normalizedSlug}:{string.Join(",", attrs)}";
        this.Roles = string.IsNullOrWhiteSpace(this.Roles) ? entry : $"{this.Roles}; {entry}";
        return this;
    }

    /// <summary>
    /// Binds a specific subject identifier (email, account ID, or <c>provider:sub</c>) to one or more roles.
    /// </summary>
    /// <param name="subjectTarget">The exact subject identifier.</param>
    /// <param name="roles">One or more role slugs.</param>
    /// <returns>This <see cref="RbacOptions"/> instance for chaining.</returns>
    public RbacOptions BindSubject(string subjectTarget, params string[] roles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectTarget);
        ArgumentNullException.ThrowIfNull(roles);
        if (roles.Length == 0)
        {
            throw new ArgumentException("At least one role slug is required.", nameof(roles));
        }

        string normalizedTarget = subjectTarget.Trim().ToLowerInvariant();
        string joinedRoles = string.Join("|", roles.Select(static r => r.Trim().ToLowerInvariant()));
        string entry = $"{normalizedTarget}={joinedRoles}";
        this.Bindings = string.IsNullOrWhiteSpace(this.Bindings) ? entry : $"{this.Bindings}; {entry}";
        return this;
    }

    /// <summary>
    /// Binds an email domain (with or without leading <c>@</c>) to one or more roles.
    /// </summary>
    /// <param name="domain">The email domain.</param>
    /// <param name="roles">One or more role slugs.</param>
    /// <returns>This <see cref="RbacOptions"/> instance for chaining.</returns>
    public RbacOptions BindDomain(string domain, params string[] roles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        string trimmed = domain.Trim();
        string target = trimmed.AsSpan().StartsWith('@') ? trimmed : "@" + trimmed;
        return this.BindSubject(target, roles);
    }

    /// <summary>
    /// Sets fallback role slugs assigned to authenticated subjects not matched by <see cref="Bindings"/>.
    /// </summary>
    /// <param name="roles">The fallback role slugs.</param>
    /// <returns>This <see cref="RbacOptions"/> instance for chaining.</returns>
    public RbacOptions WithFallbackRoles(params string[] roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        this.FallbackRoles = string.Join(";", roles.Where(static r => !string.IsNullOrWhiteSpace(r)).Select(static r => r.Trim().ToLowerInvariant()));
        return this;
    }

    /// <summary>
    /// Appends sensitive permission nodes or <c>prefix.*</c> patterns to <see cref="ExplicitOnlyGrants"/>.
    /// </summary>
    /// <param name="grants">Permission nodes or <c>prefix.*</c> patterns withheld from wildcards.</param>
    /// <returns>This <see cref="RbacOptions"/> instance for chaining.</returns>
    public RbacOptions WithExplicitOnly(params string[] grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        string joined = string.Join(";", grants.Where(static g => !string.IsNullOrWhiteSpace(g)).Select(static g => g.Trim().ToLowerInvariant()));
        if (joined.Length > 0)
        {
            this.ExplicitOnlyGrants = string.IsNullOrWhiteSpace(this.ExplicitOnlyGrants) ? joined : $"{this.ExplicitOnlyGrants}; {joined}";
        }

        return this;
    }

    /// <summary>
    /// Validates the RBAC configuration and compiles the role catalog and binding policy to catch errors eagerly at startup.
    /// </summary>
    public void Validate()
    {
        this.ValidateDataAnnotations();

        RbacCatalog catalog = this.BuildCatalog(catalogEpoch: 1);
        _ = SubjectBindingPolicy.Build(this.Bindings, catalog);
    }

    internal RbacCatalog BuildCatalog(ulong catalogEpoch)
        => RoleCatalogCompiler.CompileFromIni(
            this.Roles,
            this.RolesJsonPath,
            this.ExplicitOnlyGrants,
            this.FallbackRoles,
            catalogEpoch);
}
