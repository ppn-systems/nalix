// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Framework.Injection;
using Nalix.Runtime.Dispatching;

namespace Nalix.Hosting.Internal;

/// <summary>
/// Binds a protocol to a built-in transport: creates the protocol, then lets the transport create its listener.
/// </summary>
/// <param name="protocolType">The protocol runtime type.</param>
/// <param name="protocolFactory">Creates the protocol for a dispatch.</param>
internal abstract class ProtocolBinding(Type protocolType, Func<IPacketDispatch, IProtocol> protocolFactory) : IListenerRegistration
{
    /// <summary>
    /// Gets the transport the listener is reported under.
    /// </summary>
    protected abstract NetworkTransport Transport { get; }

    /// <inheritdoc />
    public ListenerBinding CreateListener(IPacketDispatch dispatch)
    {
        IConnectionHub hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>()
            ?? throw new InvalidOperationException("IConnectionHub is not registered. Call UseConnectionHub or ensure Build() is invoked.");

        IConnectionGuard guard = InstanceManager.Instance.GetExistingInstance<IConnectionGuard>()
            ?? throw new InvalidOperationException("IConnectionGuard is not registered.");

        IProtocol protocol = protocolFactory(dispatch);

        try
        {
            return new ListenerBinding(this.CreateTransportListener(protocol, hub, guard), protocol, protocolType, this.Transport);
        }
        catch
        {
            // The protocol is not yet in the application's list, so when the listener cannot be created
            // (for example, invalid socket options) it is disposed here instead of leaking.
            protocol.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates the transport's listener. The fluent builder is read here, so its settings may change until activation.
    /// </summary>
    protected abstract IListener CreateTransportListener(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard);
}
