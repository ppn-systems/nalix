// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Codec.Security.Datagram;
using Nalix.Framework.Injection;
using Nalix.Network.Listeners.Datagram;
using Nalix.Runtime.Dispatching;

namespace Nalix.Hosting.Internal;

/// <summary>
/// A datagram (NDP) protocol binding.
/// </summary>
/// <param name="protocolType">The protocol runtime type.</param>
/// <param name="protocolFactory">Creates the protocol for a dispatch.</param>
/// <param name="builder">The fluent builder with the port; without one, the system picks a free port.</param>
internal sealed class DatagramProtocolBinding(
    Type protocolType,
    Func<IPacketDispatch, IProtocol> protocolFactory,
    ProtocolBindingBuilder builder) : ProtocolBinding(protocolType, protocolFactory)
{
    /// <inheritdoc />
    protected override NetworkTransport Transport => NetworkTransport.DATAGRAM;

    /// <inheritdoc />
    protected override IListener CreateTransportListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
    {
        DatagramListener listener = new(
            builder.Port ?? 0, protocol, hub, ChaCha20Poly1305DatagramProtectionFactory.Instance, guard);

        // The ticket handler finds the listener through the instance manager.
        InstanceManager.Instance.Register<IDatagramTicketIssuer>(listener);

        return listener;
    }
}
