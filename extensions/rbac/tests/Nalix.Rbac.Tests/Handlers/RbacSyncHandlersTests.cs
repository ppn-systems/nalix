// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Framework.Memory.Objects;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Handlers;
using Nalix.Rbac.Options;
using NSubstitute;

namespace Nalix.Rbac.Tests.Handlers;

public sealed class RbacSyncHandlersTests
{
    [Fact]
    public async Task HandleAsync_WhenQueryReceived_ReturnsSnapshotWithCompiledRolesAndGrants()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("ops", PermissionLevel.OBSERVER, 10, ["metrics.read"])
            .BindSubject("ops@co.vn", "ops");
        RbacService service = new(options);
        RbacSyncHandlers handler = new(service);

        IConnection connection = CreateConnection();
        _ = await service.ResolveAndAssignAsync(connection, "ops@co.vn", scopeId: "prod");

        using RbacSync query = PacketBase<RbacSync>.Create();
        query.InitializeQuery();

        IPacketContext<RbacSync> context = Substitute.For<IPacketContext<RbacSync>>();
        _ = context.Packet.Returns(query);
        _ = context.Connection.Returns(connection);

        using RbacSync snapshot = await handler.HandleAsync(context);

        Assert.Equal(RbacSyncStage.SNAPSHOT, snapshot.Stage);
        Assert.Equal(ProtocolReason.NONE, snapshot.Reason);
        Assert.Equal(PermissionLevel.OBSERVER, snapshot.Level);
        Assert.Equal("prod", snapshot.ScopeId);
        Assert.Equal(["ops"], snapshot.GetRoles());
        Assert.True(snapshot.ToGrantSet().HasGrant("metrics.read"));
    }

    [Fact]
    public void HandleAsync_WhenInspectedViaReflection_RequiresEstablishedEncryptedSession()
    {
        MethodInfo? method = typeof(RbacSyncHandlers).GetMethod(nameof(RbacSyncHandlers.HandleAsync));
        Assert.NotNull(method);

        PacketPermissionAttribute? perm = method.GetCustomAttribute<PacketPermissionAttribute>();
        Assert.NotNull(perm);
        Assert.Equal(PermissionLevel.ESTABLISHED, perm.Level);

        PacketEncryptionAttribute? enc = method.GetCustomAttribute<PacketEncryptionAttribute>();
        Assert.NotNull(enc);
        Assert.True(enc.IsEncrypted);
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
