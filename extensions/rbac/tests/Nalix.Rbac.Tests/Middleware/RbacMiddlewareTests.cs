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
using Nalix.Codec.ProtocolFrames;
using Nalix.Framework.Memory.Objects;
using Nalix.Rbac.Attributes;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Extensions;
using Nalix.Rbac.Middleware;
using Nalix.Rbac.Options;
using Nalix.Rbac.Roles;
using Nalix.Rbac.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Rbac.Tests.Middleware;

public sealed class RbacMiddlewareTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 24, 15, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task InvokeAsync_WhenPrincipalHoldsRequiredGrant_ForwardsRequest()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("ops", PermissionLevel.OBSERVER, 10, ["metrics.read"])
            .BindSubject("ops@co.vn", "ops");
        RbacService service = new(options);
        RbacMiddleware middleware = new(service);

        IConnection connection = CreateConnection();
        _ = await service.ResolveAndAssignAsync(connection, "ops@co.vn");

        PacketMetadata metadata = CreateMetadata(
            opCode: 0x1001,
            permission: new PacketPermissionAttribute(PermissionLevel.OBSERVER),
            grant: new PacketGrantAttribute("metrics.read"));

        bool nextCalled = false;
        IPacketContext<IPacket> context = CreateContext(new RbacSync(), connection, metadata);

        await middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.CompletedTask;
        });

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_WhenPrincipalMissingGrant_DeniesWithForbiddenDirective()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("viewer", PermissionLevel.OBSERVER, 10, ["metrics.read"])
            .BindSubject("viewer@co.vn", "viewer");
        RbacService service = new(options);
        RbacMiddleware middleware = new(service);

        IConnection connection = CreateConnection();
        _ = await service.ResolveAndAssignAsync(connection, "viewer@co.vn");

        PacketMetadata metadata = CreateMetadata(
            opCode: 0x1002,
            permission: new PacketPermissionAttribute(PermissionLevel.OBSERVER),
            grant: new PacketGrantAttribute("metrics.write"));

        Directive? sentDirective = null;
        IPacketContext<IPacket> context = CreateContext(
            new RbacSync(),
            connection,
            metadata,
            onSend: pkt =>
            {
                if (pkt is Directive d)
                {
                    sentDirective = d;
                }
            });

        bool nextCalled = false;
        await middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.CompletedTask;
        });

        Assert.False(nextCalled);
        Assert.NotNull(sentDirective);
        Assert.Equal(ControlType.FAIL, sentDirective.Type);
        Assert.Equal(ProtocolReason.FORBIDDEN, sentDirective.Reason);
    }

    [Fact]
    public async Task InvokeAsync_WhenTemporaryRoleExpiredMidSession_RefreshesAndDenies()
    {
        ManualTimeProvider clock = new(s_now);
        RbacOptions options = new() { TimeProvider = clock };
        _ = options
            .DefineRole("user", PermissionLevel.USER, 0, ["chat.post"])
            .DefineRole("admin", PermissionLevel.SYSTEM_ADMINISTRATOR, 200, ["*"]);

        RbacService service = new(options);
        RbacMiddleware middleware = new(service);
        IConnection connection = CreateConnection();

        _ = await service.AssignAsync(
            connection,
            "temp@co.vn",
            [new RoleAssignment("user"), new RoleAssignment("admin", s_now.AddMinutes(1))]);

        clock.Advance(TimeSpan.FromMinutes(2));

        PacketMetadata metadata = CreateMetadata(
            opCode: 0x1003,
            permission: new PacketPermissionAttribute(PermissionLevel.SYSTEM_ADMINISTRATOR),
            grant: new PacketGrantAttribute("admin.panel"));

        Directive? sentDirective = null;
        IPacketContext<IPacket> context = CreateContext(
            new RbacSync(),
            connection,
            metadata,
            onSend: pkt =>
            {
                if (pkt is Directive d)
                {
                    sentDirective = d;
                }
            });

        bool nextCalled = false;
        await middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.CompletedTask;
        });

        Assert.False(nextCalled);
        Assert.Equal(PermissionLevel.USER, connection.Level);
        Assert.NotNull(sentDirective);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, sentDirective.Reason);
    }

    [Fact]
    public async Task InvokeAsync_WhenPrincipalRevoked_AllowsUnrestrictedButDeniesRestrictedWithTokenRevoked()
    {
        RbacOptions options = new RbacOptions()
            .DefineRole("ops", PermissionLevel.OBSERVER, 10, ["metrics.read"])
            .BindSubject("ops@co.vn", "ops");
        RbacService service = new(options);
        RbacMiddleware middleware = new(service, denyCooldownMs: 0);

        IConnection connection = CreateConnection();
        byte[] secretBytes = new byte[32];
        secretBytes[0] = 1;
        _ = connection.Secret.Returns(new Bytes32(secretBytes));
        _ = await service.ResolveAndAssignAsync(connection, "ops@co.vn");
        _ = await service.RevokeSubjectAsync("ops@co.vn");

        PacketMetadata unrestrictedMeta = CreateMetadata(
            opCode: 0x1010,
            permission: new PacketPermissionAttribute(PermissionLevel.ESTABLISHED));

        bool unrestrictedCalled = false;
        await middleware.InvokeAsync(
            CreateContext(new RbacSync(), connection, unrestrictedMeta),
            _ =>
            {
                unrestrictedCalled = true;
                return ValueTask.CompletedTask;
            });

        Assert.True(unrestrictedCalled);

        // Simulate a resumed session snapshot on a fresh connection carrying the old pre-revocation epoch.
        IConnection resumedConnection = CreateConnection();
        _ = resumedConnection.Secret.Returns(new Bytes32(secretBytes));
        RbacPrincipal stale = service.CurrentCatalog.CompilePrincipal("ops@co.vn", [new RoleAssignment("ops")], DateTimeOffset.UtcNow, epoch: 1)!;
        _ = resumedConnection.TrySetPrincipalMonotonic(stale);

        PacketMetadata restrictedMeta = CreateMetadata(
            opCode: 0x1011,
            permission: new PacketPermissionAttribute(PermissionLevel.ESTABLISHED),
            grant: new PacketGrantAttribute("metrics.read"));

        Directive? sentDirective = null;
        await middleware.InvokeAsync(
            CreateContext(new RbacSync(), resumedConnection, restrictedMeta, onSend: pkt => sentDirective = pkt as Directive),
            _ => ValueTask.CompletedTask);

        Assert.NotNull(sentDirective);
        Assert.Equal(ProtocolReason.TOKEN_REVOKED, sentDirective.Reason);
    }

    private static IConnection CreateConnection()
    {
        IConnection connection = Substitute.For<IConnection>();
        ObjectMap<AttributeKey, object> attrs = new();
        _ = connection.Attributes.Returns(attrs);
        _ = connection.Secret.Returns(Bytes32.Zero);
        return connection;
    }

    private static PacketMetadata CreateMetadata(
        ushort opCode,
        PacketPermissionAttribute? permission = null,
        PacketGrantAttribute? grant = null,
        PacketRoleAttribute? role = null)
    {
        Dictionary<Type, Attribute> custom = [];
        if (grant is not null)
        {
            custom[typeof(PacketGrantAttribute)] = grant;
        }

        if (role is not null)
        {
            custom[typeof(PacketRoleAttribute)] = role;
        }

        return new PacketMetadata(
            opCode: new PacketOpcodeAttribute(opCode),
            timeout: null,
            permission: permission,
            encryption: null,
            rateLimit: null,
            customAttributes: custom);
    }

    private static IPacketContext<IPacket> CreateContext(
        IPacket packet,
        IConnection connection,
        PacketMetadata metadata,
        Action<IPacket>? onSend = null)
    {
        IPacketSender sender = Substitute.For<IPacketSender>();
        _ = sender.SendAsync(Arg.Any<IPacket>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onSend?.Invoke(call.ArgAt<IPacket>(0));
                return ValueTask.CompletedTask;
            });

        IPacketContext<IPacket> context = Substitute.For<IPacketContext<IPacket>>();
        _ = context.Packet.Returns(packet);
        _ = context.Connection.Returns(connection);
        _ = context.Attributes.Returns(metadata);
        _ = context.Sender.Returns(sender);
        _ = context.CancellationToken.Returns(CancellationToken.None);
        return context;
    }
}
