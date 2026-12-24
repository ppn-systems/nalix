// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Framework.Injection;
using Nalix.Identity.Contracts;

namespace Nalix.Identity.Internal;

internal sealed class IdentityAuthenticator : IDisposable
{
    #region Static Fields

    private static readonly Uri s_appleJwksUri = new("https://appleid.apple.com/auth/keys", UriKind.Absolute);
    private static readonly Uri s_googleJwksUri = new("https://www.googleapis.com/oauth2/v3/certs", UriKind.Absolute);
    private static readonly Uri s_microsoftJwksUri = new("https://login.microsoftonline.com/common/discovery/v2.0/keys", UriKind.Absolute);

    #endregion Static Fields

    #region Fields

    private readonly JwksCache? _appleJwks;
    private readonly JwksCache? _googleJwks;
    private readonly JwksCache? _microsoftJwks;
    private readonly JwksCache? _customOidcJwks;
    private readonly HttpClient? _ownedHttpClient;
    private readonly IIdentityAccessResolver? _accessResolver;
    private bool _disposed;

    #endregion Fields

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Owned HttpClient and SocketsHttpHandler are disposed in IdentityAuthenticator.Dispose().")]
    public IdentityAuthenticator(IdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _accessResolver = options.AccessResolver;
        this.Policy = AccessPolicy.Build(options);
        this.TimeProvider = options.TimeProvider ?? TimeProvider.System;
        this.MaxFailedAttempts = Math.Max(1, options.MaxFailedAttempts);
        this.SetConnectionUserId = options.SetConnectionUserId;

        HttpClient httpClient;
        if (options.HttpClient is not null)
        {
            httpClient = options.HttpClient;
        }
        else
        {
            SocketsHttpHandler handler = new()
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                MaxResponseHeadersLength = 16,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                AutomaticDecompression = System.Net.DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2)
            };
            _ownedHttpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(10),
                MaxResponseContentBufferSize = 256 * 1024
            };
            httpClient = _ownedHttpClient;
        }

        if (!string.IsNullOrWhiteSpace(options.GoogleClientId))
        {
            _googleJwks = new JwksCache(
                httpClient,
                s_googleJwksUri,
                this.TimeProvider,
                options.JwksCacheDuration,
                options.JwksRefreshCooldown);
            this.GoogleVerifier = new OidcJwtVerifier(
                IdentityProvider.GOOGLE,
                _googleJwks,
                options.GoogleClientId,
                null,
                this.TimeProvider,
                options.ClockSkew,
                options.MaxTokenAge);
        }

        if (!string.IsNullOrWhiteSpace(options.MicrosoftClientId))
        {
            _microsoftJwks = new JwksCache(
                httpClient,
                s_microsoftJwksUri,
                this.TimeProvider,
                options.JwksCacheDuration,
                options.JwksRefreshCooldown);
            this.MicrosoftVerifier = new OidcJwtVerifier(
                IdentityProvider.MICROSOFT,
                _microsoftJwks,
                options.MicrosoftClientId,
                options.MicrosoftTenantId,
                this.TimeProvider,
                options.ClockSkew,
                options.MaxTokenAge);
        }

        if (!string.IsNullOrWhiteSpace(options.AppleClientId))
        {
            _appleJwks = new JwksCache(
                httpClient,
                s_appleJwksUri,
                this.TimeProvider,
                options.JwksCacheDuration,
                options.JwksRefreshCooldown);
            this.AppleVerifier = new OidcJwtVerifier(
                IdentityProvider.APPLE,
                _appleJwks,
                options.AppleClientId,
                null,
                this.TimeProvider,
                options.ClockSkew,
                options.MaxTokenAge);
        }

        if (!string.IsNullOrWhiteSpace(options.CustomOidcIssuer) &&
            !string.IsNullOrWhiteSpace(options.CustomOidcJwksUri) &&
            !string.IsNullOrWhiteSpace(options.CustomOidcClientId) &&
            Uri.TryCreate(options.CustomOidcJwksUri.Trim(), UriKind.Absolute, out Uri? customJwksUri) &&
            string.Equals(customJwksUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            _customOidcJwks = new JwksCache(
                httpClient,
                customJwksUri,
                this.TimeProvider,
                options.JwksCacheDuration,
                options.JwksRefreshCooldown);
            this.CustomOidcVerifier = new OidcJwtVerifier(
                IdentityProvider.CUSTOM_OIDC,
                _customOidcJwks,
                options.CustomOidcClientId,
                null,
                this.TimeProvider,
                options.ClockSkew,
                options.MaxTokenAge,
                options.CustomOidcIssuer);
        }

        if (!string.IsNullOrWhiteSpace(options.GitHubClientId))
        {
            this.GitHubAuthenticator = new GitHubDeviceAuthenticator(
                httpClient,
                options.GitHubClientId,
                this.TimeProvider,
                options.DeviceFlowTimeout,
                this.Policy);
        }
    }

    public AccessPolicy Policy { get; }

    public TimeProvider TimeProvider { get; }

    public int MaxFailedAttempts { get; }

    public bool SetConnectionUserId { get; }

    public OidcJwtVerifier? GoogleVerifier { get; }

    public OidcJwtVerifier? MicrosoftVerifier { get; }

    public OidcJwtVerifier? AppleVerifier { get; }

    public OidcJwtVerifier? CustomOidcVerifier { get; }

    public GitHubDeviceAuthenticator? GitHubAuthenticator { get; }

    public IIdentityAccessResolver? ResolveAccessResolver()
        => _accessResolver ?? InstanceManager.Instance.GetExistingInstance<IIdentityAccessResolver>();

    public OidcJwtVerifier? GetOidcVerifier(IdentityProvider provider) => provider switch
    {
        IdentityProvider.GOOGLE => this.GoogleVerifier,
        IdentityProvider.MICROSOFT => this.MicrosoftVerifier,
        IdentityProvider.APPLE => this.AppleVerifier,
        IdentityProvider.CUSTOM_OIDC => this.CustomOidcVerifier,
        IdentityProvider.NONE or IdentityProvider.GITHUB or _ => null
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _googleJwks?.Dispose();
        _microsoftJwks?.Dispose();
        _appleJwks?.Dispose();
        _customOidcJwks?.Dispose();
        _ownedHttpClient?.Dispose();
    }
}
