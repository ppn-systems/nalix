// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Nalix.Abstractions;
using Nalix.Abstractions.Security;
using Nalix.Abstractions.Validation;
using Nalix.Environment.Configuration.Binding;

namespace Nalix.Identity;

/// <summary>
/// Configures external identity authentication and email/domain authorization rules for <see cref="IdentityApplicationBuilderExtensions"/>.
/// </summary>
[IniComment("External identity configuration — Google/Microsoft OIDC, GitHub Device Flow, and email/domain access rules")]
public sealed partial class IdentityOptions : ConfigurationLoader, IValidatableConfiguration
{
    /// <summary>
    /// Gets or sets the semicolon- or comma-separated allowed email rules
    /// (for example <c>admin@gmail.com; ops@company.com=OBSERVER|USER</c>).
    /// </summary>
    [IniComment("Semicolon- or comma-separated allowed email rules (e.g. admin@gmail.com; ops@company.com=OBSERVER|USER)")]
    public string AllowedEmails { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the semicolon- or comma-separated allowed domain rules
    /// (for example <c>company.com; team.dev=OBSERVER|USER</c>).
    /// </summary>
    [IniComment("Semicolon- or comma-separated allowed domain rules (e.g. company.com; team.dev=OBSERVER|USER)")]
    public string AllowedDomains { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the default permission level granted when an email or domain rule omits explicit levels.
    /// </summary>
    [IniComment("Default permission level granted when an email or domain rule omits explicit levels (default: OBSERVER)")]
    [AllowedEnum]
    public PermissionLevel DefaultPermissionLevel { get; set; } = PermissionLevel.OBSERVER;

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
    /// Gets or sets an optional Microsoft Entra tenant ID (GUID) to restrict Microsoft logins to a single tenant.
    /// Empty accepts any domain-verified tenant.
    /// </summary>
    [IniComment("Optional Microsoft Entra Tenant GUID restriction (empty = any domain-verified tenant)")]
    public string MicrosoftTenantId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public GitHub OAuth / GitHub App Client ID with Device Flow enabled.
    /// Empty disables GitHub authentication.
    /// </summary>
    [IniComment("Public GitHub OAuth / GitHub App Client ID with Device Flow enabled (empty = disabled)")]
    public string GitHubClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public Apple Services ID / App ID used to verify Sign in with Apple OIDC <c>id_token</c> <c>aud</c> claims.
    /// Empty disables Apple authentication.
    /// </summary>
    [IniComment("Public Apple Services ID / Client ID for Sign in with Apple id_token verification (empty = disabled)")]
    public string AppleClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the exact HTTPS issuer (<c>iss</c>) URL for a custom OpenID Connect provider
    /// (for example Keycloak, Auth0, Okta, Cloudflare Access, or Authentik).
    /// </summary>
    [IniComment("Exact HTTPS issuer URL for custom OIDC provider (empty = disabled)")]
    public string CustomOidcIssuer { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the HTTPS JWKS endpoint URI for the custom OpenID Connect provider.
    /// </summary>
    [IniComment("HTTPS JWKS endpoint URI for custom OIDC provider (required when CustomOidcIssuer is set)")]
    public string CustomOidcJwksUri { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public Client ID (<c>aud</c>) expected in custom OpenID Connect <c>id_token</c> claims.
    /// </summary>
    [IniComment("Public Client ID (aud) for custom OIDC provider (required when CustomOidcIssuer is set)")]
    public string CustomOidcClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the allowed clock skew when validating JWT <c>exp</c>, <c>nbf</c>, and <c>iat</c> timestamps. Defaults to 60 seconds.
    /// </summary>
    [IniComment("Allowed clock skew when validating JWT exp, nbf, and iat timestamps (default: 00:01:00)")]
    [DurationRange("00:00:00", "00:15:00")]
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
    /// Authorizes a specific verified email address for one or more permission levels.
    /// </summary>
    /// <param name="email">The exact email address to allow (case-insensitive).</param>
    /// <param name="levels">The permission levels that may be requested. Defaults to <see cref="DefaultPermissionLevel"/> when omitted.</param>
    /// <returns>This <see cref="IdentityOptions"/> instance for chaining.</returns>
    public IdentityOptions AllowEmail(string email, params ReadOnlySpan<PermissionLevel> levels)
    {
        if (!Internal.AccessPolicy.TryNormalizeEmail(email, out string normalized))
        {
            throw new ArgumentException("A valid email address is required.", nameof(email));
        }

        this.AllowedEmails = APPEND_RULE(this.AllowedEmails, normalized, levels, nameof(levels));
        return this;
    }

    /// <summary>
    /// Authorizes any verified email address belonging to the specified domain for one or more permission levels.
    /// </summary>
    /// <param name="domain">The domain name (with or without a leading <c>@</c>).</param>
    /// <param name="levels">The permission levels that may be requested. Defaults to <see cref="DefaultPermissionLevel"/> when omitted.</param>
    /// <returns>This <see cref="IdentityOptions"/> instance for chaining.</returns>
    public IdentityOptions AllowDomain(string domain, params ReadOnlySpan<PermissionLevel> levels)
    {
        if (!Internal.AccessPolicy.TryNormalizeDomain(domain, out string normalized))
        {
            throw new ArgumentException("A valid domain name is required.", nameof(domain));
        }

        this.AllowedDomains = APPEND_RULE(this.AllowedDomains, normalized, levels, nameof(levels));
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
                throw new Nalix.Abstractions.Exceptions.ValidationException(
                    "CustomOidcIssuer, CustomOidcJwksUri, and CustomOidcClientId must all be configured together.");
            }

            if (!IS_VALID_HTTPS_URI(this.CustomOidcIssuer) || !IS_VALID_HTTPS_URI(this.CustomOidcJwksUri))
            {
                throw new Nalix.Abstractions.Exceptions.ValidationException(
                    "CustomOidcIssuer and CustomOidcJwksUri must be valid HTTPS URIs without embedded credentials.");
            }
        }
    }

    private static bool IS_VALID_HTTPS_URI(string raw)
        => Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri) &&
           string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
           string.IsNullOrEmpty(uri.UserInfo);

    private static string APPEND_RULE(
        string existing,
        string normalizedTarget,
        ReadOnlySpan<PermissionLevel> levels,
        string paramName)
    {
        string entry = FORMAT_RULE(normalizedTarget, levels, paramName);
        return string.IsNullOrWhiteSpace(existing) ? entry : $"{existing}; {entry}";
    }

    private static string FORMAT_RULE(
        string normalizedTarget,
        ReadOnlySpan<PermissionLevel> levels,
        string paramName)
    {
        if (levels.IsEmpty)
        {
            return normalizedTarget;
        }

        StringBuilder sb = new(normalizedTarget.Length + 32);
        _ = sb.Append(normalizedTarget);
        _ = sb.Append('=');

        int written = 0;
        for (int i = 0; i < levels.Length; i++)
        {
            PermissionLevel level = levels[i];
            if (level == PermissionLevel.NONE)
            {
                continue;
            }

            if (written > 0)
            {
                _ = sb.Append('|');
            }

            _ = sb.Append(level.ToString());
            written++;
        }

        if (written == 0)
        {
            throw new ArgumentException("At least one non-NONE permission level is required.", paramName);
        }

        return sb.ToString();
    }
}
