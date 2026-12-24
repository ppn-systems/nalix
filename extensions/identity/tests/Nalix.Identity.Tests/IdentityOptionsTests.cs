// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Environment.IO;
using Nalix.Identity.Internal;

namespace Nalix.Identity.Tests;

[Collection(TestCollections.IdentityConfiguration)]
public sealed class IdentityOptionsTests : IDisposable
{
    private readonly string _previousConfigPath;
    private readonly string _tempIniPath;

    public IdentityOptionsTests()
    {
        _previousConfigPath = ConfigurationManager.Instance.ConfigFilePath;
        _ = Directory.CreateDirectory(Directories.ConfigurationDirectory);
        _tempIniPath = Path.Combine(
            Directories.ConfigurationDirectory,
            $"identity-test-{Guid.NewGuid():N}.ini");
    }

    public void Dispose()
    {
        _ = ConfigurationManager.Instance.Remove<IdentityOptions>();
        ConfigurationManager.Instance.SetConfigFilePath(_previousConfigPath, autoReload: false);
        if (File.Exists(_tempIniPath))
        {
            File.Delete(_tempIniPath);
        }
    }

    [Fact]
    public void Ctor_WhenCreated_UsesDocumentedDefaults()
    {
        IdentityOptions options = new();

        Assert.Equal(string.Empty, options.AccessBindings);
        Assert.Equal(PermissionLevel.NONE, options.FallbackLevel);
        Assert.Equal(string.Empty, options.GoogleClientId);
        Assert.Equal(string.Empty, options.MicrosoftClientId);
        Assert.Equal(string.Empty, options.MicrosoftTenantId);
        Assert.Equal(string.Empty, options.GitHubClientId);
        Assert.Equal(string.Empty, options.AppleClientId);
        Assert.Equal(string.Empty, options.CustomOidcIssuer);
        Assert.Equal(string.Empty, options.CustomOidcJwksUri);
        Assert.Equal(string.Empty, options.CustomOidcClientId);
        Assert.Equal(TimeSpan.FromSeconds(60), options.ClockSkew);
        Assert.Equal(TimeSpan.FromHours(1), options.MaxTokenAge);
        Assert.Equal(TimeSpan.FromHours(12), options.JwksCacheDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), options.JwksRefreshCooldown);
        Assert.Equal(TimeSpan.FromMinutes(5), options.DeviceFlowTimeout);
        Assert.Equal(5, options.MaxFailedAttempts);
        Assert.True(options.SetConnectionUserId);
    }

    [Fact]
    public void Validate_WhenMaxFailedAttemptsOutOfRange_ThrowsValidationException()
    {
        IdentityOptions options = new()
        {
            MaxFailedAttempts = 0
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Fact]
    public void Validate_WhenCustomOidcPartiallyConfigured_ThrowsValidationException()
    {
        IdentityOptions options = new()
        {
            CustomOidcIssuer = "https://sso.example.com"
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Fact]
    public void Validate_WhenCustomOidcUsesInsecureHttpScheme_ThrowsValidationException()
    {
        IdentityOptions options = new()
        {
            CustomOidcIssuer = "http://sso.example.com",
            CustomOidcJwksUri = "https://sso.example.com/certs",
            CustomOidcClientId = "nalix-dashboard"
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Theory]
    [InlineData("admin@gmail.com")]
    [InlineData("admin@gmail.com=NONE")]
    [InlineData("admin@gmail.com=NONEXISTENT")]
    [InlineData("invalid-email=OBSERVER")]
    public void Validate_WhenAccessBindingsMalformed_ThrowsValidationException(string bindings)
    {
        IdentityOptions options = new()
        {
            AccessBindings = bindings
        };

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Fact]
    public void AllowEmail_WhenLevelIsNone_ThrowsArgumentOutOfRangeException()
    {
        IdentityOptions options = new();

        _ = Assert.Throws<ArgumentOutOfRangeException>(() => options.AllowEmail("admin@example.com", PermissionLevel.NONE));
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => options.AllowDomain("example.com", PermissionLevel.NONE));
    }

    [Fact]
    public void Clone_WhenRulesAndClientIdsConfigured_CopiesAllBindableProperties()
    {
        IdentityOptions source = new()
        {
            GoogleClientId = "g-id",
            MicrosoftClientId = "m-id",
            MicrosoftTenantId = "11111111-1111-1111-1111-111111111111",
            GitHubClientId = "gh-id",
            AppleClientId = "com.example.nalix",
            CustomOidcIssuer = "https://sso.example.com/realms/main",
            CustomOidcJwksUri = "https://sso.example.com/realms/main/certs",
            CustomOidcClientId = "nalix-client",
            FallbackLevel = PermissionLevel.USER,
            MaxFailedAttempts = 9,
            SetConnectionUserId = false
        };
        _ = source.AllowEmail("admin@example.com", PermissionLevel.OBSERVER);
        _ = source.AllowDomain("company.com", PermissionLevel.USER);

        IdentityOptions clone = source.Clone<IdentityOptions>();

        Assert.Equal("g-id", clone.GoogleClientId);
        Assert.Equal("m-id", clone.MicrosoftClientId);
        Assert.Equal("11111111-1111-1111-1111-111111111111", clone.MicrosoftTenantId);
        Assert.Equal("gh-id", clone.GitHubClientId);
        Assert.Equal("com.example.nalix", clone.AppleClientId);
        Assert.Equal("https://sso.example.com/realms/main", clone.CustomOidcIssuer);
        Assert.Equal("https://sso.example.com/realms/main/certs", clone.CustomOidcJwksUri);
        Assert.Equal("nalix-client", clone.CustomOidcClientId);
        Assert.Equal(PermissionLevel.USER, clone.FallbackLevel);
        Assert.Equal(9, clone.MaxFailedAttempts);
        Assert.False(clone.SetConnectionUserId);
        Assert.Equal("admin@example.com=OBSERVER; @company.com=USER", clone.AccessBindings);
    }

    [Fact]
    public void Get_WhenIniFileContainsIdentitySection_BindsEmailsDomainsAndDurations()
    {
        File.WriteAllText(_tempIniPath, """
            [Identity]
            GoogleClientId = google-public-id
            MicrosoftClientId = ms-public-id
            GitHubClientId = gh-public-id
            AppleClientId = com.example.nalix
            CustomOidcIssuer = https://sso.company.vn/realms/ops
            CustomOidcJwksUri = https://sso.company.vn/realms/ops/certs
            CustomOidcClientId = nalix-dashboard
            FallbackLevel = NONE
            AccessBindings = admin@gmail.com=OWNER; ops@company.com=USER; @company.vn=OBSERVER
            ClockSkew = 00:02:00
            MaxTokenAge = 00:30:00
            MaxFailedAttempts = 7
            SetConnectionUserId = false
            """);

        IdentityOptions loaded = ConfigurationManager.Instance.Get<IdentityOptions>(_tempIniPath, autoReload: false);
        loaded.Validate();
        AccessPolicy policy = AccessPolicy.Build(loaded);

        Assert.Equal("google-public-id", loaded.GoogleClientId);
        Assert.Equal("ms-public-id", loaded.MicrosoftClientId);
        Assert.Equal("gh-public-id", loaded.GitHubClientId);
        Assert.Equal("com.example.nalix", loaded.AppleClientId);
        Assert.Equal("https://sso.company.vn/realms/ops", loaded.CustomOidcIssuer);
        Assert.Equal("https://sso.company.vn/realms/ops/certs", loaded.CustomOidcJwksUri);
        Assert.Equal("nalix-dashboard", loaded.CustomOidcClientId);
        Assert.Equal(TimeSpan.FromMinutes(2), loaded.ClockSkew);
        Assert.Equal(TimeSpan.FromMinutes(30), loaded.MaxTokenAge);
        Assert.Equal(7, loaded.MaxFailedAttempts);
        Assert.False(loaded.SetConnectionUserId);
        Assert.True(policy.TryResolve("admin@gmail.com", out PermissionLevel adminLevel, out _));
        Assert.Equal(PermissionLevel.OWNER, adminLevel);
        Assert.True(policy.TryResolve("ops@company.com", out PermissionLevel opsLevel, out _));
        Assert.Equal(PermissionLevel.USER, opsLevel);
        Assert.True(policy.TryResolve("member@company.vn", out PermissionLevel domainLevel, out _));
        Assert.Equal(PermissionLevel.OBSERVER, domainLevel);
    }

    [Fact]
    public void UseIdentity_WhenCalledMultipleTimesOnBuilder_BuildsWithoutDuplicateRegistration()
    {
        File.WriteAllText(_tempIniPath, "[Identity]\n");
        ConfigurationManager.Instance.SetConfigFilePath(_tempIniPath, autoReload: false);

        Nalix.Hosting.INetworkApplicationBuilder builder = Nalix.Hosting.NetworkApplication.CreateBuilder()
            .UseIdentity()
            .UseIdentity(options => options.AllowEmail("admin@example.com", PermissionLevel.OBSERVER));

        using Nalix.Hosting.NetworkApplication app = builder.Build();
        Assert.NotNull(app);
    }
}
