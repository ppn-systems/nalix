// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Memory;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Metrics;
using Nalix.Network.Internal.Transport;
using AsyncCallback = Nalix.Network.Internal.Transport.AsyncCallback;

namespace Nalix.Network.Internal.Connections;

/// <summary>
/// Raises the events of a connection. Holds the steps every connection type runs the same way; when a connection
/// closes, and which pool its arguments come from, stays with the connection.
/// </summary>
/// <remarks>
/// The connection passes its backing in after reading it itself, at the moment the event runs: a queued callback may
/// run after the connection closed, when its backing already serves another connection.
/// </remarks>
internal static class ConnectionEventDispatch
{
    /// <summary>
    /// Raises <see cref="IConnection.MessageProcessing"/> and returns <paramref name="args"/>. A <see langword="null"/>
    /// <paramref name="backing"/> (closed connection) raises nothing.
    /// </summary>
    /// <remarks>
    /// Every transport hands a complete message to the frame processor through here, so this is where the protocol's
    /// received messages, and the exceptions that leave the processor, are counted.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RaiseMessageProcessing(ConnectionBacking? backing, object? sender, IConnectionEventArgs? args)
    {
        if (args is null)
        {
            return;
        }

        try
        {
            if (backing?.MessageProcessing is { } processing)
            {
                // Read before the handler runs: it may close the connection, and the backing then serves another one.
                ProtocolStatistics? statistics = backing.Statistics;
                statistics?.CountReceived();

                try
                {
                    processing(sender, args);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    statistics?.CountError();
                    throw;
                }
            }
        }
        finally
        {
            args.Dispose();
        }
    }

    /// <summary>
    /// Raises <see cref="IConnection.MessageProcessed"/> and returns <paramref name="args"/>. A <see langword="null"/>
    /// <paramref name="backing"/> (closed connection) raises nothing.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void RaiseMessageProcessed(ConnectionBacking? backing, object? sender, IConnectionEventArgs? args)
    {
        if (args is null)
        {
            return;
        }

        try
        {
            backing?.MessageProcessed?.Invoke(sender, args);
        }
        finally
        {
            args.Dispose();
        }
    }

    /// <summary>
    /// Runs or queues the post-send notification <paramref name="bridge"/> for the handlers in <paramref name="processed"/>.
    /// Takes ownership of <paramref name="args"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DispatchMessageProcessed(
        EventHandler<IConnectionEventArgs> processed, EventHandler<IConnectionEventArgs> bridge, IConnection connection, ConnectionEventArgs args)
    {
        args.Initialize(connection);

        // A protocol whose post-processing only counts the message runs it here: a thread-pool hop per sent message
        // cost a work item and a thread wake-up for that.
        if (AsyncCallback.CanPostProcessInline(processed))
        {
            AsyncCallback.InvokeInline(bridge, connection, args);
            return;
        }

        if (!AsyncCallback.Invoke(bridge, connection, args, CallbackLane.Post))
        {
            args.Dispose();
        }
    }

    /// <summary>
    /// Applies the overflow policy to a frame refused by <see cref="ConnectionBacking.TryReservePendingPacket"/>. The
    /// caller still owns <paramref name="frame"/>.
    /// </summary>
    public static void RejectOverflow(ConnectionBacking backing, IConnection connection, [Borrowed] BufferLease frame, NetworkOverflowPolicy policy)
    {
        if (policy == NetworkOverflowPolicy.Disconnect)
        {
            connection.Disconnect("Exceeded MaxPerConnectionPendingPackets threshold.");
        }
        else
        {
            // Let the protocol answer the dropped request instead of the client waiting for a reply that never comes.
            AsyncCallback.NotifyFrameRejected(backing.MessageProcessing, connection, frame.Span);
        }
    }

    /// <summary>
    /// Runs every <see cref="IConnection.ConnectionClosed"/> handler, so one that throws does not keep the others from
    /// seeing the close. The caller still owns <paramref name="args"/>.
    /// </summary>
    /// <param name="closed">The handlers to run.</param>
    /// <param name="connection">The closing connection.</param>
    /// <param name="args">The event arguments shared by all handlers.</param>
    /// <param name="logSource">The diagnostics source a handler failure is reported under.</param>
    /// <param name="logMessage">The diagnostics message of a handler failure.</param>
    public static void RaiseConnectionClosed(
        EventHandler<IConnectionEventArgs> closed, IConnection connection, IConnectionEventArgs args, string logSource, string logMessage)
    {
        foreach (Delegate handler in closed.GetInvocationList())
        {
            try
            {
                ((EventHandler<IConnectionEventArgs>)handler)(connection, args);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Error))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Error, new DiagnosticLog(logSource, logMessage, ex));
                }
            }
        }
    }
}
