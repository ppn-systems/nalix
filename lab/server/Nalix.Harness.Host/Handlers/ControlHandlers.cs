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
/// Handles authenticated administrative status queries, remote <c>server.ini</c> updates, and lifecycle transitions.
/// </summary>
[PacketHandler("Harness.Control")]
internal sealed class ControlHandlers
{
    private readonly ServerConfigStore _configStore;
    private readonly ConnectionHub _hub;
    private readonly HarnessStateStore _stateStore;
    private readonly HostSupervisorSignal _supervisor;

    public ControlHandlers(
        ServerConfigStore configStore,
        ConnectionHub hub,
        HarnessStateStore stateStore,
        HostSupervisorSignal supervisor)
    {
        _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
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
        reply.TcpPort = ServerConfigStore.CurrentTcpPort;
        reply.WebSocketPort = ServerConfigStore.CurrentWebSocketPort;
        reply.ReloadGeneration = _supervisor.ReloadGeneration;
        reply.UptimeSeconds = _supervisor.UptimeSeconds;

        if (!_supervisor.VerifyAdminKey(adminKey))
        {
            reply.Status = HarnessStatus.Unauthorized;
            reply.TcpProxyProtocolEnabled = ServerConfigStore.IsTcpProxyProtocolEnabled;
            reply.Message = "Invalid administrative key.";
            await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
            return;
        }

        if (action == ServerControlAction.EnableTcpProxyProtocol)
        {
            _configStore.SetTcpProxyProtocol(enabled: true);
        }
        else if (action == ServerControlAction.DisableTcpProxyProtocol)
        {
            _configStore.SetTcpProxyProtocol(enabled: false);
        }

        reply.Status = HarnessStatus.Ok;
        reply.ActiveConnections = _hub.Count;
        reply.StateKeyCount = _stateStore.KeyCount;
        reply.TotalMutations = _stateStore.TotalMutations;
        reply.TcpProxyProtocolEnabled = ServerConfigStore.IsTcpProxyProtocolEnabled;
        reply.Message = action switch
        {
            ServerControlAction.Status => "Host healthy.",
            ServerControlAction.ReloadRuntime => "Runtime reload scheduled.",
            ServerControlAction.RestartProcess => "Process restart scheduled.",
            ServerControlAction.Shutdown => "Server shutdown scheduled.",
            ServerControlAction.EnableTcpProxyProtocol => "TCP Proxy Protocol v2 enabled in server.ini; reloading runtime.",
            ServerControlAction.DisableTcpProxyProtocol => "TCP Proxy Protocol v2 disabled in server.ini; reloading runtime.",
            _ => "Host healthy."
        };

        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);

        if (action != ServerControlAction.Status)
        {
            _supervisor.RequestTransition(action);
        }
    }

    [PacketOpcode(HarnessOpCodes.ServerConfigRequest)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    public async ValueTask HandleConfigAsync(IPacketContext<ServerConfigRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        ServerConfigOperation operation = context.Packet.Operation;

        using PacketScope<ServerConfigReply> lease = PacketFactory<ServerConfigReply>.Acquire();
        ServerConfigReply reply = lease.Value;
        reply.Operation = operation;
        reply.ReloadGeneration = _supervisor.ReloadGeneration;
        reply.TcpPort = ServerConfigStore.CurrentTcpPort;
        reply.WebSocketPort = ServerConfigStore.CurrentWebSocketPort;
        reply.TcpProxyProtocolEnabled = ServerConfigStore.IsTcpProxyProtocolEnabled;

        if (!_supervisor.VerifyAdminKey(context.Packet.AdminKey))
        {
            reply.Status = HarnessStatus.Unauthorized;
            reply.Message = "Invalid administrative key.";
            await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);
            return;
        }

        ServerConfigState state = operation switch
        {
            ServerConfigOperation.Get => _configStore.ReadSnapshot(),
            ServerConfigOperation.ApplyHotReload => _configStore.Apply(
                context.Packet.ServerIniText,
                context.Packet.TrustedProxiesText,
                context.Packet.BlacklistText,
                context.Packet.AllowPortChange,
                context.Packet.ExpectedHashHex,
                hotReloadOnly: true),
            ServerConfigOperation.ApplyAndReloadRuntime => _configStore.Apply(
                context.Packet.ServerIniText,
                context.Packet.TrustedProxiesText,
                context.Packet.BlacklistText,
                context.Packet.AllowPortChange,
                context.Packet.ExpectedHashHex,
                hotReloadOnly: false),
            ServerConfigOperation.ResetLabDefaults => _configStore.ResetLabDefaults(),
            ServerConfigOperation.RollbackBackup => _configStore.RollbackBackup(),
            _ => new ServerConfigState(
                HarnessStatus.InvalidArgument,
                $"Unsupported configuration operation '{operation}'.",
                ServerConfigStore.CurrentTcpPort,
                ServerConfigStore.CurrentWebSocketPort,
                ServerConfigStore.IsTcpProxyProtocolEnabled,
                HasBackup: false,
                ConfigHashHex: string.Empty,
                ServerIniText: string.Empty,
                TrustedProxiesText: string.Empty,
                BlacklistText: string.Empty)
        };

        reply.Status = state.Status;
        reply.TcpPort = state.TcpPort;
        reply.WebSocketPort = state.WebSocketPort;
        reply.TcpProxyProtocolEnabled = state.TcpProxyProtocolEnabled;
        reply.HasBackup = state.HasBackup;
        reply.ConfigHashHex = state.ConfigHashHex;
        reply.Message = state.Message;
        reply.ServerIniText = state.ServerIniText;
        reply.TrustedProxiesText = state.TrustedProxiesText;
        reply.BlacklistText = state.BlacklistText;

        await context.Sender.ReplyAsync(reply, context.CancellationToken).ConfigureAwait(false);

        bool requiresRebuild = state.Status == HarnessStatus.Ok
            && operation is ServerConfigOperation.ApplyAndReloadRuntime
                or ServerConfigOperation.ResetLabDefaults
                or ServerConfigOperation.RollbackBackup;

        if (requiresRebuild)
        {
            _supervisor.RequestTransition(ServerControlAction.ReloadRuntime);
        }
    }
}
