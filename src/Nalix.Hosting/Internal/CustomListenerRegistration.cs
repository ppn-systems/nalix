// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Runtime.Dispatching;

namespace Nalix.Hosting.Internal;

/// <summary>
/// A listener added with <see cref="INetworkApplicationBuilder.AddListener"/>. It has no protocol or transport the
/// host knows of, so it is not reported.
/// </summary>
/// <param name="factory">Creates the listener.</param>
internal sealed class CustomListenerRegistration(Func<IListener> factory) : IListenerRegistration
{
    /// <inheritdoc />
    public ListenerBinding CreateListener(IPacketDispatch dispatch)
        => new(factory(), protocol: null, protocolType: null, transport: null);
}
