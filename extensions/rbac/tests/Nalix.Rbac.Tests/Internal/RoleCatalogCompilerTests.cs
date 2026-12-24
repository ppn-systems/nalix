// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Nalix.Abstractions.Security;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Tests.Internal;

public sealed class RoleCatalogCompilerTests
{
    [Fact]
    public void Compile_WithMultiParentInheritance_FlattensGrantsAndDenies()
    {
        RbacCatalog catalog = RbacCatalog.Compile(
            [
                new RoleDefinition("player", 0, PermissionLevel.USER, grants: ["command.help", "command.pos"]),
                new RoleDefinition("mod", 10, PermissionLevel.SUPERVISOR, inherits: ["player"], grants: ["command.mute"]),
                new RoleDefinition("host", 20, PermissionLevel.SUPERVISOR, inherits: ["player"], grants: ["command.weather"]),
                new RoleDefinition("gm", 30, PermissionLevel.TENANT_ADMINISTRATOR, inherits: ["mod", "host"], grants: ["command.tp", "!command.mute"])
            ],
            explicitOnlyGrants: ["system.shutdown"]);

        Assert.True(catalog.TryGetRole("gm", out CompiledRole? gm));
        Assert.NotNull(gm);
        Assert.True(gm.HasGrant("command.help"));
        Assert.True(gm.HasGrant("command.weather"));
        Assert.True(gm.HasGrant("command.tp"));
        Assert.False(gm.HasGrant("command.mute"));

        ImmutableArray<string> affected = catalog.CollectTransitivelyAffectedRoles("player");
        Assert.Equal(4, affected.Length);
        Assert.Contains("gm", affected);
    }

    [Fact]
    public void Compile_WhenInheritanceCycleExists_ThrowsValidationException()
    {
        _ = Assert.Throws<ValidationException>(() => RbacCatalog.Compile(
            [
                new RoleDefinition("a", 1, PermissionLevel.USER, inherits: ["b"]),
                new RoleDefinition("b", 2, PermissionLevel.USER, inherits: ["a"])
            ]));
    }

    [Fact]
    public void CompileFromJson_WithCarbonStyleSchema_DefaultsOmittedLevelToUserAndReadsExplicitLevels()
    {
        string json = """
        {
          "schemaVersion": 1,
          "defaultRole": "player",
          "explicitOnly": ["system.erase"],
          "roles": {
            "player": {
              "priority": 0,
              "inherits": [],
              "permissions": ["command.help", "command.list"]
            },
            "admin": {
              "priority": 80,
              "level": "SYSTEM_ADMINISTRATOR",
              "inherits": ["player"],
              "permissions": ["command.time.*", "command.ban"],
              "denies": ["command.time.freeze"]
            },
            "senior_auditor": {
              "priority": 120,
              "inherits": ["player"],
              "permissions": ["audit.read"]
            },
            "owner": {
              "priority": 255,
              "level": "OWNER",
              "inherits": ["admin"],
              "permissions": ["*"]
            }
          }
        }
        """;

        RbacCatalog catalog = RbacCatalog.CompileFromJson(json, catalogEpoch: 3);

        Assert.Equal(3UL, catalog.CatalogEpoch);
        Assert.Equal(["player"], catalog.FallbackRoles);
        Assert.True(catalog.TryGetRole("admin", out CompiledRole? admin));
        Assert.NotNull(admin);
        Assert.Equal(PermissionLevel.SYSTEM_ADMINISTRATOR, admin.Level);
        Assert.True(admin.HasGrant("command.time.set"));
        Assert.False(admin.HasGrant("command.time.freeze"));

        // Omitted level must remain USER regardless of priority.
        Assert.True(catalog.TryGetRole("senior_auditor", out CompiledRole? auditor));
        Assert.NotNull(auditor);
        Assert.Equal(PermissionLevel.USER, auditor.Level);

        Assert.True(catalog.TryGetRole("owner", out CompiledRole? owner));
        Assert.NotNull(owner);
        Assert.Equal(PermissionLevel.OWNER, owner.Level);
        Assert.False(owner.HasGrant("system.erase"));
    }

    [Fact]
    public void Compile_WhenChildRegrantsParentDeny_AllowsGrantInChild()
    {
        RbacCatalog catalog = RbacCatalog.Compile(
        [
            new RoleDefinition("base", 0, PermissionLevel.USER, grants: ["chat.*", "!chat.pin"]),
            new RoleDefinition("pinned_user", 10, PermissionLevel.USER, inherits: ["base"], grants: ["chat.pin"])
        ]);

        Assert.True(catalog.TryGetRole("base", out CompiledRole? baseRole));
        Assert.False(baseRole!.HasGrant("chat.pin"));

        Assert.True(catalog.TryGetRole("pinned_user", out CompiledRole? childRole));
        Assert.True(childRole!.HasGrant("chat.pin"));
    }

    [Fact]
    public void Ctor_WithInvalidSlugCharacters_ThrowsArgumentException()
    {
        _ = Assert.Throws<ArgumentException>(() => new RoleDefinition("bad:slug", 0, PermissionLevel.USER));
        _ = Assert.Throws<ArgumentException>(() => new RoleDefinition("bad slug", 0, PermissionLevel.USER));
    }
}
