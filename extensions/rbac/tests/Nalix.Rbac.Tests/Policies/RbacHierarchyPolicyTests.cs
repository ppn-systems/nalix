// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Security;
using Nalix.Rbac.Policies;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Tests.Policies;

public sealed class RbacHierarchyPolicyTests
{
    [Fact]
    public void CanAssignRole_WhenCallerLacksRoleGrant_ReturnsFalseToPreventLateralEscalation()
    {
        RbacCatalog catalog = RbacCatalog.Compile(
            [
                new RoleDefinition("manager", 50, PermissionLevel.SUPERVISOR, grants: ["staff.read"]),
                new RoleDefinition("finance_clerk", 10, PermissionLevel.USER, grants: ["finance.pay"]),
                new RoleDefinition("staff_helper", 10, PermissionLevel.USER, grants: ["staff.read"])
            ]);

        RbacPrincipal caller = catalog.CompilePrincipal(
            "manager@co.vn",
            [new RoleAssignment("manager")],
            DateTimeOffset.UtcNow,
            epoch: 1)!;

        Assert.True(catalog.TryGetRole("finance_clerk", out CompiledRole? financeRole));
        Assert.True(catalog.TryGetRole("staff_helper", out CompiledRole? helperRole));

        Assert.False(RbacHierarchyPolicy.CanAssignRole(caller, financeRole!));
        Assert.True(RbacHierarchyPolicy.CanAssignRole(caller, helperRole!));
    }

    [Fact]
    public void KeepsPermanentRole_WhenOwnerExpires_ReturnsFalse()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddDays(1);

        Assert.False(RbacHierarchyPolicy.KeepsPermanentRole(
            [new RoleAssignment("owner", expiry)],
            "owner"));

        Assert.True(RbacHierarchyPolicy.KeepsPermanentRole(
            [new RoleAssignment("owner")],
            "owner"));
    }

    [Fact]
    public void CanManageTarget_WithRestrictedWildcardOrMissingPrefix_DeniesEscalation()
    {
        RbacCatalog catalog = RbacCatalog.Compile(
        [
            new RoleDefinition("restricted_owner", 255, PermissionLevel.OWNER, grants: ["*", "!billing.*"]),
            new RoleDefinition("billing_admin", 200, PermissionLevel.SYSTEM_ADMINISTRATOR, grants: ["billing.*"]),
            new RoleDefinition("chat_mod", 50, PermissionLevel.SUPERVISOR, grants: ["chat.*"]),
            new RoleDefinition("billing_user", 10, PermissionLevel.USER, grants: ["billing.read"])
        ]);

        RbacPrincipal restrictedOwner = catalog.CompilePrincipal("ro", [new RoleAssignment("restricted_owner")], DateTimeOffset.UtcNow, 1)!;
        RbacPrincipal billingTarget = catalog.CompilePrincipal("bt", [new RoleAssignment("billing_user")], DateTimeOffset.UtcNow, 1)!;
        RbacPrincipal chatMod = catalog.CompilePrincipal("cm", [new RoleAssignment("chat_mod")], DateTimeOffset.UtcNow, 1)!;

        Assert.True(catalog.TryGetRole("billing_admin", out CompiledRole? billingAdminRole));
        Assert.False(RbacHierarchyPolicy.CanAssignRole(restrictedOwner, billingAdminRole!));
        Assert.False(RbacHierarchyPolicy.CanManageTarget(restrictedOwner, billingTarget));
        Assert.False(RbacHierarchyPolicy.CanManageTarget(chatMod, billingTarget));
    }
}
