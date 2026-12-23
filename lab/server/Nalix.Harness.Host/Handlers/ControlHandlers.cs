// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Harness.Contracts.Control;
using Nalix.Harness.Contracts.Wire;
using Nalix.Harness.Host.Application;
using Nalix.Harness.Host.Configuration;
using Nalix.Harness.Host.Domain;
using Nalix.Network.Connections;

namespace Nalix.Harness.Host.Handlers;

/// <summary>
/// Handles authenticated administrative status queries and lifecycle transitions.
/// </summary>
[PacketHandler("Harness.Control")]
internal sealed class ControlHandlers
{
    private readonly HostOptions _options;
    private readonly ConnectionHub _hub;
    private readonly HarnessStateStore _stateStore;
    private readonly HostSupervisorSignal _supervisor;

    public ControlHandlers(
        HostOptions options,
        ConnectionHub hub,
        HarnessStateStore stateStore,
        HostSupervisorSignal supervisor)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
    }

    [PacketOpcode(HarnessOpCodes.ServerControlRequest)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public async ValueTask HandleControlAsync(IPacketContext<ServerControlRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        ServerControlAction action = context.Packet.Action;
        string adminKey = context.Packet.AdminKey;

        using PacketScope<ServerControlReply> lease = PacketFactory<ServerControlReply>.Acquire();
        ServerControlReply reply = lease.Value;
        reply.Action = action;
        reply.TcpPort = _options.TcpPort;
        reply.WebSocketPort = _options.WebSocketPort;
        reply.ReloadGeneration = _supervisor.ReloadGeneration;
        reply.UptimeSeconds = _supervisor.UptimeSeconds;

        if (!_supervisor.VerifyAdminKey(adminKey))
        {
            reply.Status = HarnessStatus.Unauthorized;
            reply.Message = "Invalid administrative key.";
            await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
            return;
        }

        reply.Status = HarnessStatus.Ok;
        reply.ActiveConnections = _hub.Count;
        reply.StateKeyCount = _stateStore.KeyCount;
        reply.TotalMutations = _stateStore.TotalMutations;
        reply.TcpProxyProtocolEnabled = action switch
        {
            ServerControlAction.Status or ServerControlAction.ReloadRuntime or ServerControlAction.RestartProcess or ServerControlAction.Shutdown => _supervisor.TcpProxyProtocolEnabled,
            ServerControlAction.EnableTcpProxyProtocol => true,
            ServerControlAction.DisableTcpProxyProtocol => false,
            _ => _supervisor.TcpProxyProtocolEnabled
        };
        reply.Message = action switch
        {
            ServerControlAction.Status => "Host healthy.",
            ServerControlAction.ReloadRuntime => "Runtime reload scheduled.",
            ServerControlAction.RestartProcess => "Process restart scheduled.",
            ServerControlAction.Shutdown => "Server shutdown scheduled.",
            ServerControlAction.EnableTcpProxyProtocol => "TCP Proxy Protocol v2 enabled; reloading runtime.",
            ServerControlAction.DisableTcpProxyProtocol => "TCP Proxy Protocol v2 disabled; reloading runtime.",
            _ => "Host healthy."
        };

        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);

        if (action != ServerControlAction.Status)
        {
            _supervisor.RequestTransition(action);
        }
    }
}
