// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Rbac.Contracts;

namespace Nalix.Rbac.Tests.Contracts;

public sealed class RbacSyncTests
{
    [Fact]
    public void Serialize_WhenSnapshotInitialized_RoundTripsAllFields()
    {
        RbacSync packet = new();
        packet.InitializeSnapshot(
            PermissionLevel.SYSTEM_ADMINISTRATOR,
            priority: 200,
            epoch: 42,
            hasWildcardAll: true,
            expiresAtUnixMs: 1700000000000,
            scopeId: "org-1",
            roles: "admin;observer",
            grants: "*;system.shutdown",
            denies: "billing.*",
            explicitOnly: "system.shutdown");

        byte[] bytes = packet.Serialize();
        RbacSync restored = RbacSync.Deserialize(bytes);

        Assert.Equal((ushort)ProtocolOpCode.RBAC_SYNC, restored.Header.OpCode);
        Assert.Equal(RbacSyncStage.SNAPSHOT, restored.Stage);
        Assert.Equal(PermissionLevel.SYSTEM_ADMINISTRATOR, restored.Level);
        Assert.Equal((short)200, restored.RolePriority);
        Assert.Equal(42UL, restored.Epoch);
        Assert.True(restored.HasWildcardAll);
        Assert.Equal(1700000000000L, restored.ExpiresAtUnixMs);
        Assert.Equal("org-1", restored.ScopeId);
        Assert.Equal(["admin", "observer"], restored.GetRoles());

        RbacGrantSet grantSet = restored.ToGrantSet();
        Assert.True(grantSet.HasGrant("metrics.read"));
        Assert.True(grantSet.HasGrant("system.shutdown"));
        Assert.False(grantSet.HasGrant("billing.refund"));
    }

    [Fact]
    public void Validate_WhenQueryHasNonEmptyPayload_ReturnsFalse()
    {
        RbacSync query = new();
        query.InitializeQuery();
        Assert.True(query.Validate(out string? validError));
        Assert.Null(validError);

        query.Roles = "admin";
        Assert.False(query.Validate(out string? invalidError));
        Assert.NotNull(invalidError);
    }

    [Fact]
    public void Validate_WhenSnapshotHasZeroEpochOrNegativeExpiry_ReturnsFalse()
    {
        RbacSync snapshot = new();
        snapshot.InitializeSnapshot(PermissionLevel.USER, 0, 1, false, 0, "", "user", "chat.post", "", "");
        Assert.True(snapshot.Validate(out _));

        snapshot.Epoch = 0;
        Assert.False(snapshot.Validate(out _));

        snapshot.Epoch = 1;
        snapshot.ExpiresAtUnixMs = -1;
        Assert.False(snapshot.Validate(out _));
    }
}
