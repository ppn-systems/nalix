// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Identity.Contracts;

namespace Nalix.Identity.Internal;

internal sealed class IdentityAuthenticator : IDisposable
{
    private static readonly Uri s_googleJwksUri = new("https://www.googleapis.com/oauth2/v3/certs", UriKind.Absolute);
    private static readonly Uri s_microsoftJwksUri = new("https://login.microsoftonline.com/common/discovery/v2.0/keys", UriKind.Absolute);

    private readonly HttpClient? _ownedHttpClient;
    private readonly JwksCache? _googleJwks;
    private readonly JwksCache? _microsoftJwks;
    private bool _disposed;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability", "CA2000:Dispose objects before losing scope",
        Justification = "Owned HttpClient and SocketsHttpHandler are disposed in IdentityAuthenticator.Dispose().")]
    public IdentityAuthenticator(IdentityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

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
                AllowAutoRedirect = false,
                MaxResponseHeadersLength = 16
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

    public GitHubDeviceAuthenticator? GitHubAuthenticator { get; }

    public OidcJwtVerifier? GetOidcVerifier(IdentityProvider provider) => provider switch
    {
        IdentityProvider.GOOGLE => this.GoogleVerifier,
        IdentityProvider.MICROSOFT => this.MicrosoftVerifier,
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
        _ownedHttpClient?.Dispose();
    }
}
