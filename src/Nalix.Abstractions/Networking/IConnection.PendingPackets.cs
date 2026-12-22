// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Abstractions.Networking;

/// <summary>
/// Exposes how many received packets of a connection are still waiting for, or running in, their processing callback.
/// </summary>
/// <remarks>
/// A connection type that queues received packets implements this so that a graceful shutdown waits for them before
/// it closes the connection. A connection that does not implement it is treated as having nothing pending.
/// </remarks>
public interface IConnectionPendingPackets
{
    /// <summary>
    /// Gets the number of received packets whose processing callback has not completed yet.
    /// Implementations must allow reads from any thread, also after the connection was disposed.
    /// </summary>
    int PendingPackets { get; }
}
