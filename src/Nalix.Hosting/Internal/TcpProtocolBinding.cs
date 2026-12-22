// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Runtime.Dispatching;

namespace Nalix.Hosting.Internal;

/// <summary>
/// A TCP protocol binding.
/// </summary>
/// <param name="protocolType">The protocol runtime type.</param>
/// <param name="protocolFactory">Creates the protocol for a dispatch.</param>
/// <param name="builder">The fluent builder with the port; without one, the configured default port is used.</param>
internal sealed class TcpProtocolBinding(
    Type protocolType,
    Func<IPacketDispatch, IProtocol> protocolFactory,
    ProtocolBindingBuilder builder) : ProtocolBinding(protocolType, protocolFactory)
{
    /// <inheritdoc />
    protected override NetworkTransport Transport => NetworkTransport.TCP;

    /// <inheritdoc />
    protected override IListener CreateTransportListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        => builder.Port is ushort port
            ? new TcpServerListener(port, protocol, hub, guard)
            : new TcpServerListener(protocol, hub, guard);
}
