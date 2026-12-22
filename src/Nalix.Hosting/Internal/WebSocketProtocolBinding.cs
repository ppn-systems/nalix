// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Runtime.Dispatching;

namespace Nalix.Hosting.Internal;

/// <summary>
/// A WebSocket protocol binding.
/// </summary>
/// <param name="protocolType">The protocol runtime type.</param>
/// <param name="protocolFactory">Creates the protocol for a dispatch.</param>
/// <param name="builder">The fluent builder with the port, path and HTTP routes; what it leaves unset comes from the options.</param>
internal sealed class WebSocketProtocolBinding(
    Type protocolType,
    Func<IPacketDispatch, IProtocol> protocolFactory,
    WebSocketBindingBuilder builder) : ProtocolBinding(protocolType, protocolFactory)
{
    /// <inheritdoc />
    protected override NetworkTransport Transport => NetworkTransport.WEBSOCKET;

    /// <inheritdoc />
    protected override IListener CreateTransportListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
    {
        ushort? port = builder.Port;
        string? path = builder.Path;

        WebSocketServerListener listener;
        if (port.HasValue || path is not null)
        {
            NetworkWebSocketOptions wsOpt = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
            listener = new(port ?? wsOpt.Port, path ?? wsOpt.Path, protocol, hub, guard);
        }
        else
        {
            listener = new(protocol, hub, guard);
        }

        for (int i = 0; i < builder.HttpRoutes.Count; i++)
        {
            HttpRouteRegistration route = builder.HttpRoutes[i];
            if (route.Method == HttpMethodType.Post)
            {
                listener.MapPost(route.Path, route.Handler);
            }
            else
            {
                listener.MapGet(route.Path, route.Handler);
            }
        }

        return listener;
    }
}
