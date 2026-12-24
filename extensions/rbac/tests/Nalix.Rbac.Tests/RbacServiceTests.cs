// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Rbac.Extensions;
using Nalix.Rbac.Options;
using Nalix.Rbac.Roles;
using Nalix.Rbac.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Rbac.Tests;

[Collection(TestCollections.RbacConfiguration)]
public sealed class RbacServiceTests : IDisposable
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        _ = InstanceManager.Instance.RemoveInstance(typeof(IConnectionHub));
        _ = InstanceManager.Instance.RemoveInstance(typeof(IRbacPrincipalResolver));
    }

    [Fact]
    public void TrySetPrincipalMonotonic_WhenOlderEpochArrivesLate_IgnoresStalePrincipal()
    {
        RbacCatalog catalog = RbacCatalog.Compile(
        [
            new RoleDefinition("viewer", 10, PermissionLevel.OBSERVER, grants: ["metrics.read"]),
            new RoleDefinition("admin", 200, PermissionLevel.SYSTEM_ADMINISTRATOR, grants: ["*"])
        ]);

        RbacPrincipal newer = catalog.CompilePrincipal("u1", [new RoleAssignment("viewer")], s_now, epoch: 10)!;
        RbacPrincipal stale = catalog.CompilePrincipal("u1", [new RoleAssignment("admin")], s_now, epoch: 5)!;

        IConnection connection = CreateConnection();
        Assert.True(connection.TrySetPrincipalMonotonic(newer));
        Assert.False(connection.TrySetPrincipalMonotonic(stale));

        Assert.True(connection.TryGetRbacPrincipal(out RbacPrincipal? active));
        Assert.Equal(10UL, active.Epoch);
        Assert.Equal(PermissionLevel.OBSERVER, connection.Level);
        Assert.False(connection.HasGrant("users.ban"));
    }

    [Fact]
    public async Task RevokeSubject_WhenCalledOnLiveHub_ClearsPrincipalDowngradesAndBlocksResume()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("admin", PermissionLevel.SYSTEM_ADMINISTRATOR, 200, ["*"])
            .BindSubject("alice@co.vn", "admin");
        options.DisconnectOnRevoke = false;

        RbacService service = new(options);
        IConnection connection = CreateConnection();

        (RbacPrincipal? assigned, ProtocolReason reason) = await service.ResolveAndAssignAsync(connection, "alice@co.vn");
        Assert.Equal(ProtocolReason.NONE, reason);
        Assert.NotNull(assigned);
        Assert.Equal(PermissionLevel.SYSTEM_ADMINISTRATOR, connection.Level);

        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.ListConnections().Returns([connection]);
        InstanceManager.Instance.Register(hub);

        int revokedCount = await service.RevokeSubjectAsync("alice@co.vn");
        Assert.Equal(1, revokedCount);
        Assert.False(connection.TryGetRbacPrincipal(out _));
        Assert.Equal(PermissionLevel.NONE, connection.Level);
        Assert.True(service.IsPrincipalRevoked(assigned));
    }

    [Fact]
    public async Task ReloadCatalog_WhenRoleLevelChanges_UpdatesLiveConnections()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("mod", PermissionLevel.USER, 10, ["chat.mute"])
            .BindSubject("bob@co.vn", "mod");

        RbacService service = new(options);
        IConnection connection = CreateConnection();
        _ = await service.ResolveAndAssignAsync(connection, "bob@co.vn");
        Assert.Equal(PermissionLevel.USER, connection.Level);

        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.ListConnections().Returns([connection]);
        InstanceManager.Instance.Register(hub);

        RbacCatalog updatedCatalog = RbacCatalog.Compile(
        [
            new RoleDefinition("mod", 50, PermissionLevel.SUPERVISOR, grants: ["chat.mute", "chat.ban"])
        ], catalogEpoch: 2);

        int updated = await service.ReloadCatalogAsync(updatedCatalog);
        Assert.Equal(1, updated);
        Assert.Equal(PermissionLevel.SUPERVISOR, connection.Level);
        Assert.True(connection.HasGrant("chat.ban"));
    }

    [Fact]
    public async Task CompilePrincipal_WhenTemporaryRoleExpires_PrunesExpiredGrant()
    {
        ManualTimeProvider clock = new(s_now);
        RbacOptions options = new() { TimeProvider = clock };
        _ = options
            .DefineRole("user", PermissionLevel.USER, 0, ["chat.post"])
            .DefineRole("temp_admin", PermissionLevel.SYSTEM_ADMINISTRATOR, 200, ["*"]);

        RbacService service = new(options);
        IConnection connection = CreateConnection();

        RbacPrincipal? assigned = await service.AssignAsync(
            connection,
            "temp@co.vn",
            [
                new RoleAssignment("user"),
                new RoleAssignment("temp_admin", s_now.AddMinutes(5))
            ]);

        Assert.NotNull(assigned);
        Assert.Equal(PermissionLevel.SYSTEM_ADMINISTRATOR, connection.Level);
        Assert.False(assigned.HasExpiredAssignmentAt(clock.GetUtcNow()));

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.True(assigned.HasExpiredAssignmentAt(clock.GetUtcNow()));

        RbacPrincipal? refreshed = service.RefreshExpiredPrincipal(connection, assigned);
        Assert.NotNull(refreshed);
        Assert.Equal(PermissionLevel.USER, connection.Level);
        Assert.False(connection.HasGrant("admin.delete"));
        Assert.True(connection.HasGrant("chat.post"));
    }

    [Fact]
    public async Task RevokeSubject_WhenOneSocketThrowsOnPush_ContinuesAndDisconnects()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("admin", PermissionLevel.SYSTEM_ADMINISTRATOR, 200, ["*"])
            .BindSubject("alice@co.vn", "admin");
        options.AutoPushSyncOnChange = true;
        options.DisconnectOnRevoke = true;

        RbacService service = new(options);
        IConnection broken = CreateConnection();
        _ = await service.ResolveAndAssignAsync(broken, "alice@co.vn");

        IConnection.ITransport brokenTransport = Substitute.For<IConnection.ITransport>();
        _ = brokenTransport.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException(new ObjectDisposedException("socket")));
        _ = broken.Transport.Returns(brokenTransport);

        IConnection healthy = CreateConnection();
        _ = await service.ResolveAndAssignAsync(healthy, "alice@co.vn");

        IConnectionHub hub = Substitute.For<IConnectionHub>();
        _ = hub.ListConnections().Returns([broken, healthy]);
        InstanceManager.Instance.Register(hub);

        int count = await service.RevokeSubjectAsync("alice@co.vn");
        Assert.Equal(2, count);
        broken.Received(1).Disconnect(Arg.Any<string>());
        healthy.Received(1).Disconnect(Arg.Any<string>());
    }

    private static IConnection CreateConnection()
    {
        IConnection connection = Substitute.For<IConnection>();
        ObjectMap<AttributeKey, object> attrs = new();
        _ = connection.Attributes.Returns(attrs);
        _ = connection.Secret.Returns(Bytes32.Zero);
        return connection;
    }
}
