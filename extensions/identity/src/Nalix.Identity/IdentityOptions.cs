// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Security;
using Nalix.Abstractions.Validation;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Identity;

/// <summary>
/// Configuration options for <see cref="IdentityApplicationBuilderExtensions.UseIdentity(Nalix.Hosting.INetworkApplicationBuilder)"/>.
/// Binds from the <c>[Identity]</c> section of Nalix's standard INI configuration file.
/// </summary>
[IniComment("External identity configuration — Google/Microsoft/Apple/Custom OIDC, GitHub Device Flow, and access bindings")]
public sealed partial class IdentityOptions : ConfigurationLoader, IValidatableConfiguration
{
    /// <summary>
    /// Gets or sets the semicolon- or comma-separated <c>target=LEVEL</c> access bindings
    /// (for example <c>admin@gmail.com=OWNER; @company.com=OBSERVER</c>).
    /// </summary>
    [IniComment("Semicolon- or comma-separated target=LEVEL bindings (e.g. admin@gmail.com=OWNER; @company.com=OBSERVER)")]
    public string AccessBindings { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the fallback <see cref="PermissionLevel"/> granted to verified users not matched by <see cref="AccessBindings"/>.
    /// Defaults to <see cref="PermissionLevel.NONE"/> (fail-closed <c>FORBIDDEN</c>); open apps can set e.g. <see cref="PermissionLevel.USER"/>.
    /// </summary>
    [IniComment("Fallback PermissionLevel for verified users not in AccessBindings (default: NONE = deny with FORBIDDEN; e.g. USER)")]
    [AllowedEnum]
    public PermissionLevel FallbackLevel { get; set; } = PermissionLevel.NONE;

    /// <summary>
    /// Gets or sets the public Google OAuth 2.0 Client ID used to verify Google OIDC <c>id_token</c> <c>aud</c> claims.
    /// Empty disables Google authentication.
    /// </summary>
    [IniComment("Public Google OAuth 2.0 Client ID for OIDC id_token verification (empty = disabled)")]
    public string GoogleClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public Microsoft Entra Application (client) ID used to verify Microsoft OIDC <c>id_token</c> <c>aud</c> claims.
    /// Empty disables Microsoft authentication.
    /// </summary>
    [IniComment("Public Microsoft Entra Application Client ID for OIDC id_token verification (empty = disabled)")]
    public string MicrosoftClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional Microsoft Entra tenant GUID (<c>xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx</c>).
    /// When set, tokens issued by other Microsoft tenants are rejected.
    /// </summary>
    [IniComment("Optional Microsoft Entra tenant GUID; when set, tokens from other tenants are rejected")]
    public string MicrosoftTenantId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public GitHub OAuth App or GitHub App Client ID used for server-driven RFC 8628 Device Flow.
    /// Empty disables GitHub authentication. No <c>client_secret</c> is required.
    /// </summary>
    [IniComment("Public GitHub OAuth/App Client ID for Device Flow (no client_secret required; empty = disabled)")]
    public string GitHubClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Sign in with Apple Services ID / App ID used to verify Apple OIDC <c>id_token</c> <c>aud</c> claims.
    /// Empty disables Apple authentication.
    /// </summary>
    [IniComment("Apple Services ID / App ID for Sign in with Apple id_token verification (empty = disabled)")]
    public string AppleClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the exact expected <c>iss</c> HTTPS URL for a custom OIDC provider (Keycloak, Auth0, Okta, Cloudflare Access, Authentik, etc.).
    /// Must be configured together with <see cref="CustomOidcJwksUri"/> and <see cref="CustomOidcClientId"/>.
    /// </summary>
    [IniComment("Custom OIDC issuer HTTPS URL (must match token iss; set together with CustomOidcJwksUri and CustomOidcClientId)")]
    public string CustomOidcIssuer { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the JWKS HTTPS endpoint URL for the custom OIDC provider.
    /// </summary>
    [IniComment("Custom OIDC JWKS HTTPS URI used to fetch signing keys")]
    public string CustomOidcJwksUri { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public Client ID (<c>aud</c> claim) expected for tokens from the custom OIDC provider.
    /// </summary>
    [IniComment("Custom OIDC public Client ID (expected aud claim)")]
    public string CustomOidcClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the allowed clock skew when validating JWT <c>exp</c>, <c>nbf</c>, and <c>iat</c>. Defaults to 60 seconds.
    /// </summary>
    [IniComment("Allowed clock skew for OIDC JWT timestamps (default: 00:01:00)")]
    [DurationRange("00:00:00", "00:10:00")]
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets or sets the maximum accepted age of an OIDC <c>id_token</c> since its <c>iat</c> claim. Defaults to 1 hour.
    /// </summary>
    [IniComment("Maximum accepted OIDC id_token age since its iat claim (default: 01:00:00)")]
    [DurationRange("00:00:30", "1.00:00:00")]
    public TimeSpan MaxTokenAge { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets how long fetched JWKS public keys remain cached before a scheduled refresh. Defaults to 12 hours.
    /// </summary>
    [IniComment("Duration fetched JWKS public keys remain cached before refresh (default: 12:00:00)")]
    [DurationRange("00:01:00", "7.00:00:00")]
    public TimeSpan JwksCacheDuration { get; set; } = TimeSpan.FromHours(12);

    /// <summary>
    /// Gets or sets the minimum cooldown between forced JWKS refreshes triggered by an unknown <c>kid</c>. Defaults to 5 minutes.
    /// </summary>
    [IniComment("Minimum cooldown between forced JWKS refreshes triggered by an unknown kid (default: 00:05:00)")]
    [DurationRange("00:00:00", "01:00:00")]
    public TimeSpan JwksRefreshCooldown { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets the maximum server-side lifetime for a pending GitHub Device Flow session. Defaults to 5 minutes.
    /// </summary>
    [IniComment("Maximum server-side lifetime for a pending GitHub Device Flow challenge (default: 00:05:00)")]
    [DurationRange("00:00:30", "00:15:00")]
    public TimeSpan DeviceFlowTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets the maximum number of failed authentication attempts allowed per connection before rate limiting. Defaults to 5.
    /// </summary>
    [IniComment("Maximum failed authentication attempts allowed per connection before rate limiting (default: 5)")]
    [ValueRange(1, 100)]
    public int MaxFailedAttempts { get; set; } = 5;

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="Nalix.Abstractions.Networking.IConnection.UserId"/> is populated with the verified email on success. Defaults to <see langword="true"/>.
    /// </summary>
    [IniComment("If true, populates IConnection.UserId with the verified email address on success (default: true)")]
    public bool SetConnectionUserId { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional <see cref="System.Net.Http.HttpClient"/> used for JWKS and GitHub Device Flow requests.
    /// When <see langword="null"/>, an internal AOT-safe <see cref="System.Net.Http.HttpClient"/> is created and managed by the extension.
    /// </summary>
    [ConfiguredIgnore("Runtime HTTP transport override for custom proxies or testing")]
    public HttpClient? HttpClient { get; set; }

    /// <summary>
    /// Gets or sets the <see cref="System.TimeProvider"/> used for token timestamps, JWKS caching, and Device Flow deadlines.
    /// </summary>
    [ConfiguredIgnore("Runtime clock override for deterministic testing")]
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets an optional <see cref="IIdentityAccessResolver"/> invoked after external identity verification
    /// to resolve final authorization (for example RBAC roles or database account lookups).
    /// When <see langword="null"/>, the runtime checks <see cref="Nalix.Framework.Injection.InstanceManager"/> before falling back to <see cref="AccessBindings"/>.
    /// </summary>
    [ConfiguredIgnore("Runtime authorization / RBAC resolver override")]
    public IIdentityAccessResolver? AccessResolver { get; set; }

    /// <summary>
    /// Binds a specific verified email address to the specified <see cref="PermissionLevel"/>.
    /// </summary>
    /// <param name="email">The exact email address to allow (case-insensitive).</param>
    /// <param name="level">The permission level granted to the verified email.</param>
    /// <returns>This <see cref="IdentityOptions"/> instance for chaining.</returns>
    public IdentityOptions AllowEmail(string email, PermissionLevel level)
    {
        if (!Internal.AccessPolicy.TryNormalizeEmail(email, out string normalized))
        {
            throw new ArgumentException("A valid email address is required.", nameof(email));
        }

        VALIDATE_NON_NONE_LEVEL(level, nameof(level));
        this.AccessBindings = APPEND_BINDING(this.AccessBindings, normalized, level);
        return this;
    }

    /// <summary>
    /// Binds any verified email address belonging to the specified domain to the specified <see cref="PermissionLevel"/>.
    /// </summary>
    /// <param name="domain">The domain name (with or without a leading <c>@</c>).</param>
    /// <param name="level">The permission level granted to matching verified emails.</param>
    /// <returns>This <see cref="IdentityOptions"/> instance for chaining.</returns>
    public IdentityOptions AllowDomain(string domain, PermissionLevel level)
    {
        if (!Internal.AccessPolicy.TryNormalizeDomain(domain, out string normalized))
        {
            throw new ArgumentException("A valid domain name is required.", nameof(domain));
        }

        VALIDATE_NON_NONE_LEVEL(level, nameof(level));
        this.AccessBindings = APPEND_BINDING(this.AccessBindings, $"@{normalized}", level);
        return this;
    }

    /// <summary>
    /// Validates the configuration options.
    /// </summary>
    public void Validate()
    {
        this.ValidateDataAnnotations();

        bool hasIssuer = !string.IsNullOrWhiteSpace(this.CustomOidcIssuer);
        bool hasJwks = !string.IsNullOrWhiteSpace(this.CustomOidcJwksUri);
        bool hasClient = !string.IsNullOrWhiteSpace(this.CustomOidcClientId);

        if (hasIssuer || hasJwks || hasClient)
        {
            if (!hasIssuer || !hasJwks || !hasClient)
            {
                throw new ValidationException(
                    "CustomOidcIssuer, CustomOidcJwksUri, and CustomOidcClientId must all be configured together.");
            }

            if (!IS_VALID_HTTPS_URI(this.CustomOidcIssuer) || !IS_VALID_HTTPS_URI(this.CustomOidcJwksUri))
            {
                throw new ValidationException(
                    "CustomOidcIssuer and CustomOidcJwksUri must be valid HTTPS URIs without embedded credentials.");
            }
        }

        _ = Internal.AccessPolicy.Build(this);
    }

    private static bool IS_VALID_HTTPS_URI(string raw)
        => Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri) &&
           string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
           string.IsNullOrEmpty(uri.UserInfo);

    private static void VALIDATE_NON_NONE_LEVEL(PermissionLevel level, string paramName)
    {
        if (level == PermissionLevel.NONE || !Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                level,
                "A defined non-NONE PermissionLevel is required.");
        }
    }

    private static string APPEND_BINDING(
        string existing,
        string normalizedTarget,
        PermissionLevel level)
    {
        string entry = $"{normalizedTarget}={level}";
        return string.IsNullOrWhiteSpace(existing) ? entry : $"{existing}; {entry}";
    }
}
