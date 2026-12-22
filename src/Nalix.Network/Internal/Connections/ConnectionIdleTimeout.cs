// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Network.Internal.Time;

namespace Nalix.Network.Internal.Connections;

/// <summary>
/// What the connections tracked by a <see cref="TimingWheel"/> (TCP and WebSocket) do with their place in it.
/// </summary>
internal static class ConnectionIdleTimeout
{
    /// <summary>Changes the idle timeout of <paramref name="connection"/> and reschedules it.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="newTimeoutMs"/> is not positive.</exception>
    public static void Update(TimingWheel.ITimeoutTrackedConnection connection, TimingWheel timingWheel, int newTimeoutMs)
    {
        if (newTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(newTimeoutMs), "Idle timeout must be a positive integer.");
        }

        if (connection.IdleTimeoutMs == newTimeoutMs)
        {
            return; // No change needed
        }

        connection.IdleTimeoutMs = newTimeoutMs;

        // Only reschedule a connection the wheel is tracking. One that was never registered (its listener has
        // idle timeouts disabled) or has already closed must not be put into the wheel by a timeout change.
        if (!connection.IsRegisteredInWheel)
        {
            return;
        }

        timingWheel.Unregister(connection);
        timingWheel.Register(connection);
    }

    /// <summary>
    /// Breaks the reference chain from the wheel to a closed connection, so the GC can collect the connection
    /// immediately instead of waiting for the 102s wheel rotation.
    /// </summary>
    /// <remarks>
    /// Call it after the close handlers have run: <see cref="TimingWheel.Unregister"/> needs the task to remove it from
    /// its bucket.
    /// </remarks>
    public static void BreakWheelReference(TimingWheel.ITimeoutTrackedConnection connection)
    {
        TimingWheel.TimeoutTask? task = connection.TimeoutTask;
        if (task is not null)
        {
            task.Conn = null;
            connection.TimeoutTask = null;
        }
    }
}
