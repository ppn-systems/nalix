// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Network.Internal.Protocol;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Internal.Transport;
using Nalix.Network.RateLimiting;

namespace Nalix.Network.Listeners.Tcp;

public abstract partial class TcpListenerBase
{
    /// <summary>
    /// Reads the Proxy Protocol header of accepted sockets when the protocol is enabled.
    /// </summary>
    private protected readonly ProxyHeaderReader _proxyReader;

    /// <summary>
    /// Admits a socket whose Proxy Protocol header is complete: checks the client it names against the connection
    /// limiter and initializes the connection. The <see cref="ProxyHeaderReader"/> closes the socket unless the result
    /// is <see cref="AcceptConnectionResult.Accepted"/> or <see cref="AcceptConnectionResult.Pending"/>.
    /// </summary>
    /// <remarks>
    /// Any bytes received after the proxy header are injected back into the connection
    /// transport so application data already read during the handshake is preserved.
    /// </remarks>
    private AcceptResult AcceptProxiedSocket(Socket socket, SocketEndpoint source, int headerBytesConsumed, byte[]? receiveBuffer, int bytesReceived)
    {
        // Zero-alloc reject path if using the default ConnectionGuard.
        // TryAccept(SocketEndpoint) avoids IPEndPoint construction.
        // If the parser returned Empty (LOCAL command), fall back to socket remote endpoint. Equality ignores the port,
        // so a proxied source of 0.0.0.0 also equals Empty; tell them apart by the port a parsed source always carries,
        // so that address goes to the limiter (which rejects it, as it does ::) instead of passing as the proxy itself.
        bool proxied = source.HasPort;
        bool accepted;
        if (proxied)
        {
            if (_limiter is ConnectionGuard cg)
            {
                accepted = cg.TryAccept(source);
            }
            else
            {
                accepted = _limiter.TryAccept(new IPEndPoint(source.ToIPAddress(), source.Port));
            }
        }
        else
        {
            IPEndPoint fallbackIp;
            try
            {
                fallbackIp = (IPEndPoint)socket.RemoteEndPoint!;
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // The socket was closed (e.g. by the header-timeout sweep) while this read was completing.
                this.Metrics.RECORD_PROXY_ERROR();
                return new AcceptResult(AcceptConnectionResult.Failed, null);
            }

            accepted = _limiter.TryAccept(fallbackIp);
        }

        if (!accepted)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                    new DiagnosticLog("NW.TcpListenerBase:OnProxyReadCompleted", "proxy-rate-limit-drop"));
            }

            this.Metrics.RECORD_LIMITER_REJECTION();
            return new AcceptResult(AcceptConnectionResult.RejectedByLimiter, null);
        }

        // Accept path: construct IPEndPoint only now (needed for Connection constructor).
        IPEndPoint? realIp = proxied
            ? new IPEndPoint(source.ToIPAddress(), source.Port)
            : null;

        try
        {
            return this.ProcessProxyAcceptedSocket(socket, realIp, headerBytesConsumed, receiveBuffer, bytesReceived);
        }
        catch (ObjectDisposedException)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                    new DiagnosticLog("NW.TcpListenerBase:OnProxyReadCompleted", "socket-disposed-during-init"));
            }
        }
        catch (SocketException ex) when (
            ex.SocketErrorCode is
            SocketError.ConnectionReset or
            SocketError.ConnectionAborted or
            SocketError.OperationAborted)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                    new DiagnosticLog("NW.TcpListenerBase:OnProxyReadCompleted", $"socket-error-during-init socket-error={ex.SocketErrorCode}", ex));
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted,
                    new DiagnosticLog("NW.TcpListenerBase:OnProxyReadCompleted", "init-error", ex));
            }
        }

        return new AcceptResult(AcceptConnectionResult.Failed, null);
    }
}
