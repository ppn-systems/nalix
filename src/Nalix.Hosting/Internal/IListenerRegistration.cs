// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Runtime.Dispatching;

namespace Nalix.Hosting.Internal;

/// <summary>
/// A listener the host was configured with. The listener itself is created only when the application is activated,
/// once per activation.
/// </summary>
internal interface IListenerRegistration
{
    /// <summary>
    /// Creates the listener, and the protocol it feeds when it has one.
    /// </summary>
    /// <param name="dispatch">The packet dispatch of the activation that creates the listener.</param>
    ListenerBinding CreateListener(IPacketDispatch dispatch);
}
