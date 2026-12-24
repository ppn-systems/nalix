// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel.DataAnnotations;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Environment.IO;
using Nalix.Rbac.Options;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Tests.Options;

[Collection(TestCollections.RbacConfiguration)]
public sealed class RbacOptionsTests : IDisposable
{
    private readonly string _previousConfigPath;
    private readonly string _tempIniPath;
    private readonly string _tempJsonPath;

    public RbacOptionsTests()
    {
        _previousConfigPath = ConfigurationManager.Instance.ConfigFilePath;
        _ = Directory.CreateDirectory(Directories.ConfigurationDirectory);
        _tempIniPath = Path.Combine(Directories.ConfigurationDirectory, $"rbac-opt-{Guid.NewGuid():N}.ini");
        _tempJsonPath = Path.Combine(Directories.ConfigurationDirectory, $"rbac-roles-{Guid.NewGuid():N}.json");
    }

    public void Dispose()
    {
        _ = ConfigurationManager.Instance.Remove<RbacOptions>();
        ConfigurationManager.Instance.SetConfigFilePath(_previousConfigPath, autoReload: false);
        if (File.Exists(_tempIniPath))
        {
            File.Delete(_tempIniPath);
        }

        if (File.Exists(_tempJsonPath))
        {
            File.Delete(_tempJsonPath);
        }
    }

    [Fact]
    public void Validate_WhenBoundFromIniFile_CompilesRolesAndBindings()
    {
        File.WriteAllText(_tempIniPath, """
            [Rbac]
            Roles = viewer:level=OBSERVER,priority=10,grants=metrics.read; admin:level=OWNER,priority=255,inherits=viewer,grants=*
            Bindings = ops@company.vn=admin; @company.vn=viewer
            FallbackRoles = viewer
            ExplicitOnlyGrants = system.shutdown
            EnableSyncEndpoint = true
            """);

        RbacOptions options = ConfigurationManager.Instance.Get<RbacOptions>(_tempIniPath, autoReload: false);
        options.Validate();

        RbacCatalog catalog = options.BuildCatalog(1);
        Assert.Equal(2, catalog.Roles.Count);
        Assert.True(catalog.TryGetRole("admin", out CompiledRole? admin));
        Assert.NotNull(admin);
        Assert.True(admin.HasGrant("metrics.read"));
        Assert.False(admin.HasGrant("system.shutdown"));
    }

    [Fact]
    public void Validate_WhenRolesJsonPathConfigured_LoadsExternalJsonCatalog()
    {
        File.WriteAllText(_tempJsonPath, """
        {
          "roles": {
            "player": { "priority": 0, "permissions": ["chat.post"] },
            "gm": { "priority": 50, "inherits": ["player"], "permissions": ["world.*"] }
          }
        }
        """);

        RbacOptions options = new()
        {
            RolesJsonPath = _tempJsonPath,
            FallbackRoles = "player"
        };
        _ = options.BindSubject("gm@game.vn", "gm");
        options.Validate();

        RbacCatalog catalog = options.BuildCatalog(1);
        Assert.True(catalog.TryGetRole("gm", out CompiledRole? gm));
        Assert.NotNull(gm);
        Assert.True(gm.HasGrant("chat.post"));
        Assert.True(gm.HasGrant("world.tp"));
    }

    [Fact]
    public void Validate_WhenBindingReferencesUnknownRole_ThrowsValidationException()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("viewer", PermissionLevel.OBSERVER, 10, ["metrics.read"])
            .BindSubject("ops@company.vn", "missing_role");

        _ = Assert.Throws<ValidationException>(options.Validate);
    }

    [Fact]
    public void Validate_WhenIniOverridesJsonRole_ReplacesDefinitionCleanly()
    {
        File.WriteAllText(_tempJsonPath, """
        {
          "roles": {
            "viewer": { "priority": 10, "level": "OBSERVER", "grants": ["metrics.read"] }
          }
        }
        """);

        RbacOptions options = new()
        {
            RolesJsonPath = _tempJsonPath,
            Roles = "viewer:level=SUPERVISOR,priority=25,grants=metrics.read|logs.read"
        };
        options.Validate();

        RbacCatalog catalog = options.BuildCatalog(1);
        Assert.True(catalog.TryGetRole("viewer", out CompiledRole? viewer));
        Assert.Equal(PermissionLevel.SUPERVISOR, viewer!.Level);
        Assert.True(viewer.HasGrant("logs.read"));
    }
}
