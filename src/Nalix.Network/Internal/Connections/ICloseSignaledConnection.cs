// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Network.Internal.Connections;

/// <summary>
/// Internal marker implemented by connection types that expose whether close signaling has already started,
/// allowing <see cref="Nalix.Network.Connections.ConnectionHub"/> to detect and remove ghost registrations
/// uniformly across TCP, WebSocket, and Datagram connections.
/// </summary>
internal interface ICloseSignaledConnection
{
    bool IsCloseSignaled { get; }
}
