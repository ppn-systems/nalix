// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Memory;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Internal.WebSockets;

#pragma warning disable IDE0079
#pragma warning disable CA2213
#pragma warning disable CA1031
#pragma warning disable CA2000

namespace Nalix.Network.Listeners.Web;

public abstract partial class WebSocketListenerBase
{
    [DebuggerStepThrough]
    internal override AcceptResult ProcessAcceptedSocket(Socket socket, PooledAcceptContext context)
    {
        // For non-proxy connections, we intercept here
        if (!socket.Connected || socket.Handle.ToInt64() == -1)
        {
            SafeCloseSocket(socket);
            return new AcceptResult(AcceptConnectionResult.InvalidSocket, null);
        }

        if (socket.RemoteEndPoint is not IPEndPoint ip || !this.Limiter.TryAccept(ip))
        {
            this.Metrics.RECORD_LIMITER_REJECTION();
            SafeCloseSocket(socket);
            return new AcceptResult(AcceptConnectionResult.RejectedByLimiter, null);
        }

        if (!this.InitializeOptions(socket))
        {
            this.Limiter.Release(ip);
            SafeCloseSocket(socket);
            this.Metrics.RECORD_ERROR();
            return new AcceptResult(AcceptConnectionResult.Failed, null);
        }

        if (!this.BeginWebSocketHandshake(socket, null, null, 0, 0))
        {
            // The caller returns the context for every result other than Pending/Accepted.
            // Returning it here as well put the same instance in the pool twice.
            return new AcceptResult(AcceptConnectionResult.RejectedByLimiter, null);
        }

        // Return context to pool since we don't need it for WS handshake
        ObjectPoolManager.Shared.Return(context);
        return new AcceptResult(AcceptConnectionResult.Pending, null);
    }

    [DebuggerStepThrough]
    internal override AcceptResult ProcessProxyAcceptedSocket(Socket socket, EndPoint? realEndPoint, int headerBytesConsumed, byte[]? receiveBuffer, int bytesReceived)
    {
        if (!this.InitializeOptions(socket))
        {
            try
            {
                if ((realEndPoint ?? socket.RemoteEndPoint) is IPEndPoint ip)
                {
                    _limiter.Release(ip);
                }
            }
            catch { }
            SafeCloseSocket(socket);
            this.Metrics.RECORD_ERROR();
            return new AcceptResult(AcceptConnectionResult.Failed, null);
        }

        int extraBytes = (receiveBuffer != null && bytesReceived > headerBytesConsumed)
            ? bytesReceived - headerBytesConsumed
            : 0;

        return this.BeginWebSocketHandshake(socket, realEndPoint, receiveBuffer, headerBytesConsumed, extraBytes)
            ? new AcceptResult(AcceptConnectionResult.Pending, null)
            : new AcceptResult(AcceptConnectionResult.RejectedByLimiter, null);
    }

    private bool BeginWebSocketHandshake(Socket socket, EndPoint? realEndPoint, byte[]? proxyBuffer, int proxyOffset, int proxyBytesReceived)
    {
        int maxPendingUpgrades = _wsconfig.MaxPendingUpgrades;
        lock (_wsUpgradeLock)
        {
            if (maxPendingUpgrades > 0 && _pendingUpgradeCount >= maxPendingUpgrades)
            {
                this.Metrics.RECORD_LIMITER_REJECTION();
                try
                {
                    if ((realEndPoint ?? socket.RemoteEndPoint) is IPEndPoint ip)
                    {
                        _limiter.Release(ip);
                    }
                }
                catch { }

                try
                {
                    socket.SendTimeout = 1000;
                    _ = SendAll(socket, ServiceUnavailableResponse);
                }
                catch { }

                SafeCloseSocket(socket);
                return false;
            }
        }

        WebSocketUpgradeContext state = ObjectPoolManager.Shared.Get<WebSocketUpgradeContext>();
        state.Socket = socket;
        state.RealEndPoint = realEndPoint;
        state.HandshakeStartTimeTicks = Stopwatch.GetTimestamp();

        if (proxyBuffer != null && proxyBytesReceived > 0)
        {
            state.Buffer = BufferLease.ByteArrayPool.Rent(Math.Max(_wsconfig.MaxUpgradeRequestSize, proxyBytesReceived));
            Buffer.BlockCopy(proxyBuffer, proxyOffset, state.Buffer, 0, proxyBytesReceived);
            state.BytesReceived = proxyBytesReceived;
        }
        else
        {
            state.Buffer = BufferLease.ByteArrayPool.Rent(_wsconfig.MaxUpgradeRequestSize);
            state.BytesReceived = 0;
        }

#pragma warning disable CA2000
        if (!_wsReceiveArgsPool.TryPop(out SocketAsyncEventArgs? args))
        {
            args = new SocketAsyncEventArgs();
            args.Completed += this.OnWebSocketReadCompleted;
        }
#pragma warning restore CA2000

        args.UserToken = state;

        lock (_wsUpgradeLock)
        {
            if (maxPendingUpgrades > 0 && _pendingUpgradeCount >= maxPendingUpgrades)
            {
                this.Metrics.RECORD_LIMITER_REJECTION();
                try
                {
                    socket.SendTimeout = 1000;
                    _ = SendAll(socket, ServiceUnavailableResponse);
                }
                catch { }

                this.ReleaseWsUpgradeContext(state, args, success: false);
                return false;
            }

            this.EnqueueWsUpgradeContext(state);
        }

        // Attach the buffer before any receive is posted: the proxy path below may post one
        // through ProcessWebSocketUpgradeBuffer, which only moves the offset of the current buffer.
        args.SetBuffer(state.Buffer, 0, state.Buffer.Length);

        if (state.BytesReceived > 0)
        {
            this.ProcessWebSocketUpgradeBuffer(socket, state, args);
            return true;
        }

        bool pending = false;
        try
        {
            pending = socket.ReceiveAsync(args);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            this.AbortPendingUpgrade(state, args);
            return true;
        }

        if (!pending)
        {
            this.OnWebSocketReadCompleted(socket, args);
        }

        return true;
    }

    internal void OnWebSocketReadCompleted(object? sender, SocketAsyncEventArgs args)
    {
        WebSocketUpgradeContext state = (WebSocketUpgradeContext)args.UserToken!;

        if (args.SocketError != SocketError.Success || args.BytesTransferred == 0)
        {
            this.AbortPendingUpgrade(state, args);
            return;
        }

        state.BytesReceived += args.BytesTransferred;
        this.ProcessWebSocketUpgradeBuffer(sender, state, args);
    }

    private void ProcessWebSocketUpgradeBuffer(object? sender, WebSocketUpgradeContext state, SocketAsyncEventArgs args)
    {
        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(new ReadOnlySpan<byte>(state.Buffer, 0, state.BytesReceived));

        if (result.IsMalformed)
        {
            this.RejectPendingUpgrade(state, args, BadRequestResponse);
            return;
        }

        long totalRequiredBytes = (long)result.BytesConsumed + result.ContentLength;
        int maxAllowedBytes = Math.Min(state.Buffer.Length, _wsconfig.MaxUpgradeRequestSize);

        if (result.IsHeaderComplete && (result.ContentLength < 0 || totalRequiredBytes > maxAllowedBytes))
        {
            this.RejectPendingUpgrade(state, args, PayloadTooLargeResponse);
            return;
        }

        if (!result.IsHeaderComplete || state.BytesReceived < totalRequiredBytes)
        {
            this.ReadMoreOfUpgradeRequest(sender, state, args, maxAllowedBytes);
            return;
        }

        if (this.TryAnswerHttpRoute(state, args, in result))
        {
            return;
        }

        if (!result.IsValid)
        {
            this.RejectPendingUpgrade(state, args, result.HasUnsupportedVersion ? UpgradeRequiredResponse : NotFoundResponse);
            return;
        }

        // Handshake parsed successfully!
        if (!this.TryDetachOwnedWsUpgradeContext(state, args))
        {
            return;
        }

        if (this.TryAdmitUpgrade(state, args, in result))
        {
            this.CompleteUpgrade(state, args, in result);
        }
    }

    /// <summary>
    /// Takes the context off the pending list and answers it with an HTTP error, unless the sweep or shutdown owns it.
    /// </summary>
    private void RejectPendingUpgrade(WebSocketUpgradeContext state, SocketAsyncEventArgs args, ReadOnlySpan<byte> response)
    {
        if (!this.TryDetachOwnedWsUpgradeContext(state, args))
        {
            return;
        }
        this.Metrics.RECORD_ERROR();
        this.SEND_STATIC_RESPONSE(state, args, response);
    }

    /// <summary>
    /// Takes the context off the pending list and closes it without a response, unless the sweep or shutdown owns it.
    /// </summary>
    private void AbortPendingUpgrade(WebSocketUpgradeContext state, SocketAsyncEventArgs args)
    {
        if (!this.TryDetachOwnedWsUpgradeContext(state, args))
        {
            return;
        }
        this.FailUpgrade(state, args);
    }

    /// <summary>
    /// Records an error and closes a context the caller already owns, without a response.
    /// </summary>
    private void FailUpgrade(WebSocketUpgradeContext state, SocketAsyncEventArgs args)
    {
        this.Metrics.RECORD_ERROR();
        this.ReleaseWsUpgradeContext(state, args, success: false);
    }

    /// <summary>
    /// Posts the next receive for an incomplete request, or drops it once it fills <paramref name="maxAllowedBytes"/>.
    /// </summary>
    private void ReadMoreOfUpgradeRequest(object? sender, WebSocketUpgradeContext state, SocketAsyncEventArgs args, int maxAllowedBytes)
    {
        // If incomplete, check if we've exceeded the max request size
        if (state.BytesReceived >= maxAllowedBytes)
        {
            this.AbortPendingUpgrade(state, args);
            return;
        }

        // Incomplete, read more into the same buffer
        args.SetBuffer(state.BytesReceived, state.Buffer.Length - state.BytesReceived);
        try
        {
            if (!state.Socket!.ReceiveAsync(args))
            {
                this.OnWebSocketReadCompleted(sender, args);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            this.AbortPendingUpgrade(state, args);
        }
    }

    /// <summary>
    /// Answers a request whose path is a registered HTTP route. Returns <see langword="false"/> when it is not one.
    /// </summary>
    private bool TryAnswerHttpRoute(WebSocketUpgradeContext state, SocketAsyncEventArgs args, in WebSocketUpgradeResult result)
    {
        if (!_httpRoutes.TryMatch(
            result.HttpMethod,
            result.Path,
            out HttpRouteEntry matchedRoute,
            out bool isOptionsPreflight,
            out bool methodNotAllowed))
        {
            return false;
        }

        if (!this.TryDetachOwnedWsUpgradeContext(state, args))
        {
            return true;
        }

        if (isOptionsPreflight)
        {
            this.SEND_STATIC_RESPONSE(state, args, CorsPreflightResponse);
        }
        else if (methodNotAllowed)
        {
            this.SEND_STATIC_RESPONSE(state, args, MethodNotAllowedResponse);
        }
        else
        {
            this.DISPATCH_HTTP_ROUTE(state, args, in result, in matchedRoute);
        }

        return true;
    }

    /// <summary>
    /// Checks the path, then the origin, of a valid upgrade request. When one is refused the request is answered and
    /// its context released here.
    /// </summary>
    private bool TryAdmitUpgrade(WebSocketUpgradeContext state, SocketAsyncEventArgs args, in WebSocketUpgradeResult result)
    {
        // Validate path
        string requestPath = Encoding.UTF8.GetString(result.Path);
        if (!IsPathMatch(requestPath, _path))
        {
            // RFC 6455 section 4.2.2: a resource the server does not serve is answered with an HTTP error.
            this.Metrics.RECORD_ERROR();
            this.SEND_STATIC_RESPONSE(state, args, NotFoundResponse);
            return false;
        }

        string? origin = result.Origin.IsEmpty ? null : Encoding.UTF8.GetString(result.Origin);
        if (!_wsconfig.IsOriginAllowed(origin))
        {
            // CSWSH protection: reject before the 101 upgrade so no connection/session is created.
            this.Metrics.RECORD_ERROR();
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog(
                    "NW.ws:origin", $"ws-origin-rejected port={_config.Port} origin={(origin is null ? "<missing>" : SanitizeForLog(origin))} remote={state.Socket?.RemoteEndPoint}"));
            }

            this.SEND_STATIC_RESPONSE(state, args, ForbiddenOriginResponse);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Answers an admitted upgrade request with 101 Switching Protocols and hands its socket to a new connection.
    /// Releases the context on every path.
    /// </summary>
    private void CompleteUpgrade(WebSocketUpgradeContext state, SocketAsyncEventArgs args, in WebSocketUpgradeResult result)
    {
        // Compute Sec-WebSocket-Accept
        Span<byte> acceptKey = stackalloc byte[28]; // Base64(SHA1) = 28 bytes
        int acceptKeyLen = WebSocketUpgradeParser.ComputeAcceptKey(result.SecWebSocketKey, acceptKey);

        if (acceptKeyLen == 0)
        {
            this.FailUpgrade(state, args);
            return;
        }

        // Send 101 Switching Protocols response
        try
        {
            if (!this.TryNegotiateSubProtocol(result.SubProtocol, out string? subProtocol))
            {
                this.FailUpgrade(state, args);
                return;
            }

            // Capture socket and resolve forwarded endpoint BEFORE sending 101 Switching Protocols
            Socket socket = state.Socket!;
            if (!this.TryAdmitClientEndpoint(state, socket, in result, out EndPoint realEndPoint))
            {
                this.Metrics.RECORD_LIMITER_REJECTION();
                this.ReleaseWsUpgradeContext(state, args, success: false);
                return;
            }

            if (!SendSwitchingProtocols(socket, acceptKey[..acceptKeyLen], subProtocol))
            {
                this.FailUpgrade(state, args);
                return;
            }

            this.HandOverUpgradedSocket(state, args, socket, realEndPoint, subProtocol);
            return;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            this.Metrics.RECORD_ERROR();
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace, new DiagnosticLog("NW.WebSocketListenerBase:Handle", "handshake-send-error", ex));
            }
        }

        this.ReleaseWsUpgradeContext(state, args, success: false);
    }

    /// <summary>
    /// Picks the configured sub-protocol when the client requests it (<see langword="null"/>: none). Returns
    /// <see langword="false"/> when the client requests only others.
    /// </summary>
    private bool TryNegotiateSubProtocol(ReadOnlySpan<byte> requested, out string? subProtocol)
    {
        string configuredSubProtocol = _wsconfig.SubProtocol;
        subProtocol = null;

        if (string.IsNullOrWhiteSpace(configuredSubProtocol) || requested.IsEmpty)
        {
            return true;
        }

        if (!ContainsRequestedSubProtocol(requested, configuredSubProtocol))
        {
            return false;
        }

        subProtocol = configuredSubProtocol;
        return true;
    }

    /// <summary>
    /// Resolves the endpoint the connection is known by. A client named by a trusted forwarded header must pass the
    /// connection guard, and then holds the guard slot in place of the physical peer. Returns <see langword="false"/>
    /// when the client is refused.
    /// </summary>
    private bool TryAdmitClientEndpoint(WebSocketUpgradeContext state, Socket socket, in WebSocketUpgradeResult result, out EndPoint realEndPoint)
    {
        realEndPoint = state.RealEndPoint ?? socket.RemoteEndPoint!;

        if (state.RealEndPoint is null && this.TryResolveForwardedEndpoint(socket, result, out IPEndPoint? forwardedEndpoint, out bool rejectForwarded))
        {
            if (rejectForwarded)
            {
                return false;
            }

            if (forwardedEndpoint is not null && socket.RemoteEndPoint is IPEndPoint)
            {
                if (!_limiter.TryAccept(forwardedEndpoint))
                {
                    return false;
                }

                this.RELEASE_PHYSICAL_SLOT(socket);
                state.RealEndPoint = forwardedEndpoint;
                realEndPoint = forwardedEndpoint;
            }
        }

        return true;
    }

    /// <summary>
    /// Sends the 101 response. Returns <see langword="false"/> when the peer stopped taking it.
    /// </summary>
    private static bool SendSwitchingProtocols(Socket socket, ReadOnlySpan<byte> acceptKey, string? subProtocol)
    {
        // A long configured subprotocol does not fit the stack buffer, so size the response first.
        int responseLength = HandshakeResponsePrefix.Length + acceptKey.Length + HandshakeResponseSuffix.Length;
        if (subProtocol is not null)
        {
            responseLength += HandshakeSubProtocolPrefix.Length + Encoding.UTF8.GetByteCount(subProtocol);
        }

        byte[]? rentedResponse = null;
        try
        {
            Span<byte> responseBuffer = responseLength <= 256
                ? stackalloc byte[256]
                : (rentedResponse = BufferLease.ByteArrayPool.Rent(responseLength));
            int offset = 0;

            HandshakeResponsePrefix.CopyTo(responseBuffer[offset..]);
            offset += HandshakeResponsePrefix.Length;

            acceptKey.CopyTo(responseBuffer[offset..]);
            offset += acceptKey.Length;

            if (subProtocol is not null)
            {
                HandshakeSubProtocolPrefix.CopyTo(responseBuffer[offset..]);
                offset += HandshakeSubProtocolPrefix.Length;

                int bytesWritten = Encoding.UTF8.GetBytes(subProtocol, responseBuffer[offset..]);
                offset += bytesWritten;
            }

            HandshakeResponseSuffix.CopyTo(responseBuffer[offset..]);
            offset += HandshakeResponseSuffix.Length;

            // ponytail: fixed 1s timeout guards against a slow/stalled peer blocking this
            // IOCP completion thread indefinitely; make configurable if load demands it.
            socket.SendTimeout = 1000;
            return SendAll(socket, responseBuffer[..offset]);
        }
        finally
        {
            if (rentedResponse is not null)
            {
                BufferLease.ByteArrayPool.Return(rentedResponse);
            }
        }
    }

    /// <summary>
    /// Wraps the upgraded socket in a <see cref="WebSocketConnection"/>, which owns it from then on, and dispatches it.
    /// </summary>
    private void HandOverUpgradedSocket(
        WebSocketUpgradeContext state, SocketAsyncEventArgs args, Socket socket, EndPoint realEndPoint, string? subProtocol)
    {
        // Create a NetworkStream and wrap it in a WebSocket (ownsSocket: true so closing WS closes TCP socket immediately)
        // The coalescing layer lets a batch of messages leave in one socket write (see WebSocketTransport).
#pragma warning disable CA2000 // Owned by the coalescing stream, which the WebSocket disposes
        NetworkStream networkStream = new(socket, ownsSocket: true);
#pragma warning restore CA2000
        Internal.Transport.CoalescingWriteStream stream = new(networkStream);

        WebSocket webSocket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            SubProtocol = subProtocol,
            KeepAliveInterval = TimeSpan.FromSeconds(_wsconfig.KeepAliveIntervalSeconds)
        });

        WebSocketConnection? connection = new(webSocket, _protocol.OpCodeExtractor, realEndPoint, _timing, stream);
        try
        {
            connection.ConnectionClosed += this.HandleConnectionClose;
            connection.ConnectionClosed += _limiter.OnConnectionClosed;
            bool tracked = this.TrackLiveConnection(connection);
            _ = System.Threading.Interlocked.Exchange(ref state.LimiterSlotReleased, 1);
            if (!tracked)
            {
                // The listener is shutting down: the connection is already closing (1001) and owns the socket.
                connection = null;
                this.ReleaseWsUpgradeContext(state, args, success: true);
                return;
            }

            connection.AttachProtocol(_protocol);
            connection.MessageProcessed += _protocol.PostProcessMessage;
            connection.MessageProcessing += _protocol.FrameProcessor.ProcessFrame;

            if (_config.EnableTimeout)
            {
                _timing.Register(connection);
            }

            // Dispatch
            this.DISPATCH_CONNECTION(connection);
            connection = null;

            // Successfully dispatched, release context (keeps socket open)
            this.ReleaseWsUpgradeContext(state, args, success: true);
        }
        finally
        {
            connection?.Dispose();
        }
    }

    /// <summary>
    /// Gives the configured upgrade path a leading <c>/</c>, as every request path has one and as the SDK dials it,
    /// so that a value such as <c>ws</c> can match. An empty value means the default <c>/ws/</c>.
    /// </summary>
    private static string NormalizeUpgradePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/ws/";
        }

        string trimmed = path.Trim();
        return trimmed[0] == '/' ? trimmed : "/" + trimmed;
    }

    /// <summary>
    /// Case-insensitive match of the request path against the configured path: exact, or the
    /// configured path followed by <c>/</c> or <c>?</c> (any prefix when it already ends with <c>/</c>).
    /// A configured path ending with <c>/</c> also matches the same path without it, as clients commonly dial it.
    /// </summary>
    private static bool IsPathMatch(string requestPath, string path)
    {
        if (!requestPath.StartsWith(path, StringComparison.OrdinalIgnoreCase))
        {
            if (path.Length > 1 && path[^1] == '/')
            {
                ReadOnlySpan<char> bare = path.AsSpan(0, path.Length - 1);
                ReadOnlySpan<char> request = requestPath.AsSpan();
                return request.StartsWith(bare, StringComparison.OrdinalIgnoreCase)
                    && (request.Length == bare.Length || request[bare.Length] == '?');
            }

            return false;
        }

        if (requestPath.Length == path.Length || path.AsSpan().EndsWith('/'))
        {
            return true;
        }

        char next = requestPath[path.Length];
        return next is '/' or '?';
    }

    private static bool ContainsRequestedSubProtocol(ReadOnlySpan<byte> requested, string configured)
    {
        ReadOnlySpan<char> expected = configured.AsSpan().Trim();
        int start = 0;

        while (start < requested.Length)
        {
            int comma = requested[start..].IndexOf((byte)',');
            int end = comma < 0 ? requested.Length : start + comma;
            ReadOnlySpan<byte> token = TrimAsciiSpace(requested[start..end]);

            if (MatchesAscii(token, expected))
            {
                return true;
            }

            if (comma < 0)
            {
                break;
            }

            start = end + 1;
        }

        return false;
    }

    private static ReadOnlySpan<byte> TrimAsciiSpace(ReadOnlySpan<byte> value)
    {
        int start = 0;
        while (start < value.Length && value[start] <= 32)
        {
            start++;
        }

        int end = value.Length - 1;
        while (end >= start && value[end] <= 32)
        {
            end--;
        }

        return value[start..(end + 1)];
    }

    private static bool MatchesAscii(ReadOnlySpan<byte> value, ReadOnlySpan<char> expected)
    {
        if (value.Length != expected.Length)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != expected[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Detaches <paramref name="state"/> under <c>_wsUpgradeLock</c> on a completion/error path.
    /// Returns <see langword="false"/> when the handshake sweep or <c>CLEANUP_WS_UPGRADES</c>
    /// detached it first: that side then owns the context (socket close, limiter slot), so the
    /// caller must not touch the context again. The caller still owns <paramref name="args"/>
    /// (the sweep never touches it), so it is returned to the receive-args pool here.
    /// </summary>
    private bool TryDetachOwnedWsUpgradeContext(WebSocketUpgradeContext state, SocketAsyncEventArgs args)
    {
        lock (_wsUpgradeLock)
        {
            if (this.DetachWsUpgradeContext(state))
            {
                return true;
            }
        }

        if (System.Threading.Interlocked.Exchange(ref state.BufferReturned, 1) == 0 && state.Buffer is { Length: > 0 } buf)
        {
            state.Buffer = [];
            BufferLease.ByteArrayPool.Return(buf);
        }

        args.SetBuffer(null, 0, 0);
        args.UserToken = null;
        _wsReceiveArgsPool.Push(args);
        return false;
    }

    /// <summary>
    /// Unlinks <paramref name="state"/> from the pending-upgrade list. Must be called under
    /// <c>_wsUpgradeLock</c>. Returns <see langword="true"/> only if this call removed it, which
    /// makes the caller the single owner of the context.
    /// </summary>
    private bool DetachWsUpgradeContext(WebSocketUpgradeContext state)
    {
        if (state.RemovedFromList)
        {
            return false;
        }

        state.RemovedFromList = true;

        if (state.Prev != null)
        {
            state.Prev.Next = state.Next;
        }
        else if (_wsUpgradeHead == state)
        {
            _wsUpgradeHead = state.Next;
        }

        if (state.Next != null)
        {
            state.Next.Prev = state.Prev;
        }
        else if (_wsUpgradeTail == state)
        {
            _wsUpgradeTail = state.Prev;
        }

        state.Next = null;
        state.Prev = null;
        _ = System.Threading.Interlocked.Decrement(ref _pendingUpgradeCount);
        return true;
    }

    internal void EnqueueWsUpgradeContext(WebSocketUpgradeContext state)
    {
        state.Next = null;
        state.Prev = _wsUpgradeTail;

        if (_wsUpgradeTail != null)
        {
            _wsUpgradeTail.Next = state;
        }
        else
        {
            _wsUpgradeHead = state;
        }

        _wsUpgradeTail = state;
        _ = System.Threading.Interlocked.Increment(ref _pendingUpgradeCount);
    }

    private void ReleaseWsUpgradeContext(WebSocketUpgradeContext state, SocketAsyncEventArgs args, bool success)
    {
        if (!success)
        {
            this.RELEASE_LIMITER_SLOT(state);
        }

        if (System.Threading.Interlocked.Exchange(ref state.BufferReturned, 1) == 0 && state.Buffer is { Length: > 0 } buf)
        {
            BufferLease.ByteArrayPool.Return(buf);
            state.Buffer = [];
        }

        args.SetBuffer(null, 0, 0);
        args.UserToken = null;
        _wsReceiveArgsPool.Push(args);

        if (!success && state.Socket != null)
        {
            SafeCloseSocket(state.Socket);
        }

        state.ResetForPool();
        ObjectPoolManager.Shared.Return(state);
    }

    private void SWEEP_WS_HANDSHAKE_TIMEOUTS()
        => this.CloseChainOutsideLock(this.DETACH_TIMED_OUT_WS_UPGRADES(Stopwatch.GetTimestamp()));

    /// <summary>
    /// Detaches every context whose handshake started more than the configured timeout before
    /// <paramref name="now"/> and returns them as a local chain linked via <c>.Next</c>.
    /// </summary>
    internal WebSocketUpgradeContext? DETACH_TIMED_OUT_WS_UPGRADES(long now)
    {

        // Detach timed-out contexts into a local chain (reusing their own .Next pointer --
        // zero extra allocation) while holding the lock (fast: pointer-chasing only), then
        // close the sockets AFTER releasing it. Socket.Close() can block (TCP teardown,
        // linger, OS scheduling); calling it while holding _wsUpgradeLock would stall every
        // concurrent handshake/healthz/ping request queued on that same lock in
        // BeginWebSocketHandshake / OnWebSocketReadCompleted for as long as the sweep takes
        // to close all timed-out sockets.
        WebSocketUpgradeContext? toClose = null;

        lock (_wsUpgradeLock)
        {
            WebSocketUpgradeContext? current = _wsUpgradeHead;
            while (current != null)
            {
                WebSocketUpgradeContext? next = current.Next;

                if (now - current.HandshakeStartTimeTicks <= _handshakeTimeoutTicks)
                {
                    break;
                }

                _ = this.DetachWsUpgradeContext(current);

                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Trace))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Trace,
                        new DiagnosticLog("NW.WebSocketListenerBase:Sweep", $"ws-handshake-timeout remote-endpoint={current.Socket?.RemoteEndPoint}"));
                }

                current.Next = toClose;
                toClose = current;

                current = next;
            }
        }

        return toClose;
    }

    internal void CLEANUP_WS_UPGRADES()
    {
        WebSocketUpgradeContext? toClose = null;

        // Detach each context (marking RemovedFromList) so a racing completion path sees
        // that cleanup owns it and leaves it alone.
        lock (_wsUpgradeLock)
        {
            while (_wsUpgradeHead is { } current)
            {
                _ = this.DetachWsUpgradeContext(current);
                current.Next = toClose;
                toClose = current;
            }
        }

        this.CloseChainOutsideLock(toClose);
    }

    /// <summary>
    /// Closes every socket in a locally-detached chain of <see cref="WebSocketUpgradeContext"/>
    /// (linked via <c>.Next</c>, reused as scratch space post-detach) without holding
    /// <c>_wsUpgradeLock</c>. Must be called after the lock has been released.
    /// </summary>
    /// <remarks>
    /// Each context here already consumed a ConnectionGuard accept-time slot (via
    /// <c>Limiter.TryAccept</c> in ProcessAcceptedSocket/handshake-completion) that is
    /// never released, because a stalled/timed-out handshake never reaches the point where
    /// OnConnectionClosed gets wired up. Release it here, same as RELEASE_LIMITER_SLOT does for
    /// the devops static-response close paths -- otherwise every swept/timed-out handshake leaks
    /// its slot permanently.
    /// </remarks>
    internal void CloseChainOutsideLock(WebSocketUpgradeContext? head)
    {
        WebSocketUpgradeContext? current = head;
        while (current != null)
        {
            WebSocketUpgradeContext? next = current.Next;
            current.Next = null;

            this.RELEASE_LIMITER_SLOT(current);

            if (current.Socket != null)
            {
                SafeCloseSocket(current.Socket);
            }

            current = next;
        }
    }

    private static string SanitizeForLog(string value)
    {
        const int MaxLen = 128;
        ReadOnlySpan<char> span = value.AsSpan();
        if (span.Length > MaxLen)
        {
            span = span[..MaxLen];
        }

        return string.Create(span.Length, value, static (dst, src) =>
        {
            for (int i = 0; i < dst.Length; i++)
            {
                char c = src[i];
                dst[i] = char.IsControl(c) ? '?' : c;
            }
        });
    }
}
