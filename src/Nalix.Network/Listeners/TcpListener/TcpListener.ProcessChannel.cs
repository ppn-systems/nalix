// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading;
using Nalix.Abstractions.Networking;
using Nalix.Network.Internal.Tcp;

namespace Nalix.Network.Listeners.Tcp;

public abstract partial class TcpListenerBase
{
    /// <summary>
    /// Queues accepted connections for the worker that runs <see cref="ProcessConnection"/>.
    /// </summary>
    private readonly ConnectionProcessQueue _processQueue;

    /// <summary>
    /// Starts the process queue, preceded by the PROXY header timeout sweep when that protocol is enabled.
    /// Call once during listener startup inside <c>Activate</c>.
    /// </summary>
    private void START_PROCESS_CHANNEL(CancellationToken cancellationToken)
    {
        if (_proxyConfig.Enabled)
        {
            _proxyReader.StartSweep(cancellationToken);
        }

        _processQueue.Start(cancellationToken);
    }

    /// <summary>
    /// Closes the sockets still waiting for a PROXY header, then drains and stops the process queue.
    /// Call during listener shutdown inside <c>Deactivate</c>.
    /// </summary>
    private void STOP_PROCESS_CHANNEL()
    {
        if (_proxyConfig.Enabled)
        {
            _proxyReader.StopSweep();
        }

        _processQueue.Stop();
    }

    /// <summary>
    /// Writes a newly accepted connection into the channel.
    /// Replaces <c>ThreadPool.UnsafeQueueUserWorkItem</c> in
    /// <c>AcceptConnectionsAsync</c> — call like:
    /// <c>DISPATCH_CONNECTION(connection);</c>
    /// </summary>
    /// <param name="connection"></param>
    protected internal void DISPATCH_CONNECTION(IConnection connection) => _processQueue.Enqueue(connection);
}
