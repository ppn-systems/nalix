// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Rbac.Contracts;
using Nalix.Rbac.Extensions;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Handlers;

/// <summary>
/// Handles <see cref="ProtocolOpCode.RBAC_SYNC"/> queries from authenticated connections
/// and returns their effective roles and permission snapshot.
/// </summary>
[PacketHandler("Security.Rbac")]
public sealed class RbacSyncHandlers
{
    private readonly RbacService _service;

    /// <summary>
    /// Initializes a new instance of the <see cref="RbacSyncHandlers"/> class.
    /// </summary>
    /// <param name="service">The runtime RBAC service.</param>
    public RbacSyncHandlers(RbacService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    /// <summary>
    /// Processes an inbound <see cref="RbacSync"/> query and returns a snapshot of the connection's RBAC principal.
    /// </summary>
    /// <param name="context">The packet context.</param>
    /// <returns>The pooled <see cref="RbacSync"/> response packet.</returns>
    [ReservedOpcodePermitted]
    [PacketOpcode(ProtocolOpCode.RBAC_SYNC)]
    [PacketEncryption(true)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    public ValueTask<RbacSync> HandleAsync(IPacketContext<RbacSync> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        RbacSync request = context.Packet;
        if (!request.Validate(out _) || request.Stage != RbacSyncStage.QUERY)
        {
            return new ValueTask<RbacSync>(CREATE_FAILURE(ProtocolReason.REQUEST_INVALID));
        }

        IConnection connection = context.Connection;
        if (!connection.TryGetRbacPrincipal(out RbacPrincipal? principal))
        {
            return new ValueTask<RbacSync>(CREATE_FAILURE(ProtocolReason.UNAUTHENTICATED));
        }

        if (_service.IsPrincipalRevoked(principal))
        {
            _ = connection.TryClearPrincipalMonotonic(_service.NextEpoch());
            return new ValueTask<RbacSync>(CREATE_FAILURE(ProtocolReason.TOKEN_REVOKED));
        }

        if (principal.HasExpiredAssignmentAt(_service.TimeProvider.GetUtcNow()))
        {
            principal = _service.RefreshExpiredPrincipal(connection, principal);
            if (principal is null)
            {
                return new ValueTask<RbacSync>(CREATE_FAILURE(ProtocolReason.FORBIDDEN));
            }
        }

        RbacSync response = PacketFactory<RbacSync>.Acquire().Value;
        principal.PopulateSyncPacket(response);
        return new ValueTask<RbacSync>(response);
    }

    private static RbacSync CREATE_FAILURE(ProtocolReason reason)
    {
        RbacSync response = PacketFactory<RbacSync>.Acquire().Value;
        response.InitializeFailure(reason);
        return response;
    }
}
