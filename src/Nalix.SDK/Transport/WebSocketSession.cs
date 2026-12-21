// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Internal.Ws;

namespace Nalix.SDK.Transport;

/// <summary>
/// Provides a WebSocket transport session built on <see cref="WsFrameReader"/> and <see cref="WsFrameSender"/>.
/// </summary>
public class WebSocketSession : TransportSession
{
    #region Fields

    private readonly WsFrameSender _sender;
    private readonly WsFrameReader _reader;
#pragma warning disable CA2213 // Never allocates an OS WaitHandle; left undisposed so callers queued on it when the session is disposed still get it and finish.
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
#pragma warning restore CA2213
    private readonly Lock _connectCoalesceLock = new();

#pragma warning disable CA2213
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
#pragma warning restore CA2213

    private Task? _connectingTask;
    private string? _connectingHost;
    private ushort _connectingPort;
    private int _disposed;

    // When a subclass supplies a pre-resolved dial endpoint (see ResolveDialEndpointAsync), the TCP socket is
    // opened through this invoker's ConnectCallback. ClientWebSocket does not take ownership of the invoker, so
    // it must outlive the socket and is torn down together with it in DisconnectInternalAsync.
#pragma warning disable CA2213
    private HttpMessageInvoker? _connectInvoker;
#pragma warning restore CA2213

    #endregion Fields

    #region Properties

    /// <inheritdoc/>
    public override TransportOptions Options { get; }

    /// <summary>Gets the WebSocket-specific options for this session.</summary>
    public WebSocketTransportOptions WebSocketOptions { get; }

    /// <inheritdoc/>
    public override bool IsConnected => _socket?.State == WebSocketState.Open && Volatile.Read(ref _disposed) == 0;

    /// <inheritdoc/>
    internal override bool HasDirectPendingDispatch => true;

    #endregion Properties

    #region Events

    /// <inheritdoc/>
    public override event EventHandler? OnConnected;

    /// <inheritdoc/>
    public override event EventHandler<Exception>? OnDisconnected;

    /// <inheritdoc/>
    public override event EventHandler<IBufferLease>? OnMessageReceived;

    /// <inheritdoc/>
    public override event EventHandler<Exception>? OnError;

    /// <summary>Occurs when a complete frame is received and decoded asynchronously.</summary>
    public event Func<ReadOnlyMemory<byte>, Task>? OnMessageAsync;

    #endregion Events

    #region Constructor

    /// <summary>Initializes a new instance of the <see cref="WebSocketSession"/> class.</summary>
    /// <param name="options">The transport options for this session.</param>
    /// <param name="webSocketOptions">The WebSocket-specific transport options for this session.</param>
    /// <param name="state">An optional shared runtime state instance.</param>
    public WebSocketSession(TransportOptions options, WebSocketTransportOptions? webSocketOptions = null, SessionState? state = null) : base(state)
    {
        this.Options = options ?? throw new ArgumentNullException(nameof(options));
        this.WebSocketOptions = webSocketOptions ?? new WebSocketTransportOptions();
        this.WebSocketOptions.Validate();

        // Force eager creation so the reconnect supervisor subscribes to OnDisconnected
        // before any disconnect can occur — lazy creation on first RequestAsync failure
        // would miss the very disconnect it needs to react to.
        _ = this.ReconnectSupervisor;

        _sender = new WsFrameSender(() => _socket!, options, this.State, this.HandleError);
        _reader = new WsFrameReader(() => _socket!, options, this.State, this.WebSocketOptions, this.HandleReceiveMessage, this.HandleError);
    }

    #endregion Constructor

    #region APIs

    /// <inheritdoc/>
    public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, nameof(WebSocketSession));
        ct.ThrowIfCancellationRequested();

        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        string effectiveHost = string.IsNullOrWhiteSpace(host) ? this.Options.Address : host;
        ushort effectivePort = port ?? this.Options.Port;

        Task connectTask;
        lock (_connectCoalesceLock)
        {
            if (_connectingTask is { IsCompleted: false } inFlight &&
                string.Equals(_connectingHost, effectiveHost, StringComparison.OrdinalIgnoreCase) &&
                _connectingPort == effectivePort)
            {
                connectTask = inFlight;
            }
            else
            {
                connectTask = this.ConnectCoreAsync(effectiveHost, effectivePort, raiseConnected: true, CancellationToken.None);
                if (!connectTask.IsCompleted)
                {
                    _connectingHost = effectiveHost;
                    _connectingPort = effectivePort;
                    _connectingTask = connectTask;
                }
            }
        }

        return connectTask.WaitAsync(ct);
    }

    /// <inheritdoc/>
    internal override Task ReconnectForResumeFallbackAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, nameof(WebSocketSession));
        ct.ThrowIfCancellationRequested();

        string effectiveHost = string.IsNullOrWhiteSpace(host) ? this.Options.Address : host;
        ushort effectivePort = port ?? this.Options.Port;

        return this.ConnectCoreAsync(effectiveHost, effectivePort, raiseConnected: false, ct);
    }

    /// <summary>
    /// Lets a subclass supply a pre-resolved IP endpoint to dial for this connection while the request URI keeps
    /// the original hostname, so TLS SNI and the HTTP <c>Host</c> header stay the hostname. Returning
    /// <see langword="null"/> (the default) uses the normal <see cref="ClientWebSocket"/> resolution. This exists
    /// so a transport can resolve the host itself over a specific, locked network interface and avoid the OS
    /// resolver picking a different interface.
    /// </summary>
    protected virtual ValueTask<IPEndPoint?> ResolveDialEndpointAsync(string host, ushort port, CancellationToken ct)
        => ValueTask.FromResult<IPEndPoint?>(null);

    private async Task ConnectCoreAsync(string effectiveHost, ushort effectivePort, bool raiseConnected, CancellationToken ct)
    {
        await _connectionLock.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) == 1)
        {
            // Disposed while this call waited for the lock: do not open a connection on a disposed session.
            _ = _connectionLock.Release();
            throw new ObjectDisposedException(nameof(WebSocketSession));
        }

        // #393: tracks whether THIS attempt's socket ever reached OnConnected, so the catch below
        // knows whether a raised OnDisconnected would have a matching "connected" event to pair with.
        bool connected = false;

        try
        {
            if (_socket is not null || _loopCts is not null || _loopTask is not null)
            {
                await this.DisconnectInternalAsync(waitForLoop: true, raiseDisconnected: false).ConfigureAwait(false);
            }

            // Sequence counters are not reset here: a resume continues them, and a full handshake resets them.

            _socket = new ClientWebSocket();

            if (!string.IsNullOrWhiteSpace(this.WebSocketOptions.SubProtocol))
            {
                _socket.Options.AddSubProtocol(this.WebSocketOptions.SubProtocol);
            }

            string scheme = this.WebSocketOptions.UseTls ? "wss" : "ws";
            string path = NormalizeWebSocketPath(this.WebSocketOptions.Path);
            string uriHost = effectiveHost.Contains(':', StringComparison.Ordinal) && !effectiveHost.StartsWith('[')
                ? $"[{effectiveHost}]"
                : effectiveHost;
            Uri uri = new($"{scheme}://{uriHost}:{effectivePort}{path}");

            using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (this.Options.ConnectTimeoutMillis > 0)
            {
                connectCts.CancelAfter(TimeSpan.FromMilliseconds(this.Options.ConnectTimeoutMillis));
            }

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Connecting))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Connecting, new DiagnosticLog("SDK.WebSocketSession:Connect", $"connecting uri={uri} timeout-ms={this.Options.ConnectTimeoutMillis}"));
            }

            IPEndPoint? dialEndpoint = await this.ResolveDialEndpointAsync(effectiveHost, effectivePort, connectCts.Token).ConfigureAwait(false);
            if (dialEndpoint is not null)
            {
                // Dial the pre-resolved IP via a custom ConnectCallback; the URI (and thus TLS SNI + Host header)
                // keeps the hostname. The invoker owns the TCP socket and must live as long as the ClientWebSocket,
                // so it is stored and disposed alongside the socket in DisconnectInternalAsync.
                IPEndPoint endpointToDial = dialEndpoint;
#pragma warning disable CA2000 // Ownership moves to the HttpMessageInvoker below, which disposes the handler with itself.
                SocketsHttpHandler handler = new()
                {
                    ConnectCallback = async (context, cbCt) =>
                    {
                        Socket tcp = new(SocketType.Stream, ProtocolType.Tcp)
                        {
                            NoDelay = this.Options.NoDelay,
                            SendBufferSize = this.Options.BufferSize,
                            ReceiveBufferSize = this.Options.BufferSize,
                        };
                        try
                        {
                            await tcp.ConnectAsync(endpointToDial, cbCt).ConfigureAwait(false);
                            return new NetworkStream(tcp, ownsSocket: true);
                        }
                        catch
                        {
                            tcp.Dispose();
                            throw;
                        }
                    },
                };
#pragma warning restore CA2000
                _connectInvoker = new HttpMessageInvoker(handler, disposeHandler: true);
                await _socket.ConnectAsync(uri, _connectInvoker, connectCts.Token).ConfigureAwait(false);
            }
            else
            {
                await _socket.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
            }
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Connected))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Connected, new DiagnosticLog("SDK.WebSocketSession:Connect", $"connected uri={uri}"));
            }
            connected = true;
            if (raiseConnected)
            {
                this.DispatchEvent(this.OnConnected);
            }

            _loopCts = new CancellationTokenSource();

            // Use fire-and-forget async instead of LongRunning thread —
            // LongRunning + TaskScheduler.Default deadlocks in single-threaded
            // runtimes (Blazor WASM). The async loop yields correctly via
            // ConfigureAwait(false) on both desktop and WASM.
            _loopTask = _reader.ReceiveLoopAsync(_loopCts.Token);
            this.StartKeepAliveIfEnabled();
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            // #393: when `connected` is false there is no matching "connected" event for a raised
            // OnDisconnected to pair with — suppress it and let the NetworkException thrown below be
            // the one signal. During an outage every failed retry would otherwise raise one, making
            // "one OnDisconnected per real transport close" not a guarantee callers can build on.
            await this.DisconnectInternalAsync(waitForLoop: true, raiseDisconnected: connected || !raiseConnected).ConfigureAwait(false);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.ConnectFailed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.ConnectFailed, new DiagnosticLog("SDK.WebSocketSession:Connect", "connect-failed", ex));
            }
            this.DispatchEvent(this.OnError, ex);
            throw new NetworkException($"WebSocket Connection failed: {ex.Message}", ex);
        }
        finally
        {
            lock (_connectCoalesceLock)
            {
                _connectingTask = null;
            }

            _ = _connectionLock.Release();
        }
    }

    /// <inheritdoc/>
    public override async Task DisconnectAsync()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        this.MarkIntentionalDisconnect();

        await _connectionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.DisconnectInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            // OnDisconnected only fires (and consumes the flag) when a live socket was torn
            // down. If the session was already disconnected the flag would otherwise stay set
            // and silently suppress auto-reconnect for the next genuine drop.
            _ = this.ConsumeIntentionalDisconnect();
            _ = _connectionLock.Release();
        }
    }

    private async Task DisconnectInternalAsync(ClientWebSocket? expectedSocket = null, bool waitForLoop = false, bool raiseDisconnected = true, Exception? cause = null)
    {
        ClientWebSocket? socket;
        CancellationTokenSource? loopCts;
        Task? loopTask;
        HttpMessageInvoker? invoker;

        if (expectedSocket is not null)
        {
            socket = Interlocked.CompareExchange(ref _socket, null, expectedSocket);
            if (!ReferenceEquals(socket, expectedSocket))
            {
                // The socket field has already moved to a newer connection or been cleaned up.
                // Do not tear down the newer connection!
                return;
            }

            loopCts = Interlocked.Exchange(ref _loopCts, null);
            loopTask = Interlocked.Exchange(ref _loopTask, null);
            invoker = Interlocked.Exchange(ref _connectInvoker, null);
        }
        else
        {
            loopCts = Interlocked.Exchange(ref _loopCts, null);
            loopTask = Interlocked.Exchange(ref _loopTask, null);
            socket = Interlocked.Exchange(ref _socket, null);
            invoker = Interlocked.Exchange(ref _connectInvoker, null);
        }

        // Send the close frame before stopping the receive loop: cancelling a pending ClientWebSocket.ReceiveAsync
        // aborts the socket, after which no close frame can be sent and the server only sees the TCP connection drop.
        if (socket is not null)
        {
            try
            {
                if (socket.State == WebSocketState.Open || socket.State == WebSocketState.CloseReceived)
                {
                    using CancellationTokenSource cts = new(TimeSpan.FromSeconds(2));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client disconnected", cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    this.DispatchEvent(this.OnError, ex);
                }
            }
        }

        try
        {
#pragma warning disable CA1849
            loopCts?.Cancel();
#pragma warning restore CA1849
        }
        catch (ObjectDisposedException ex)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                this.DispatchEvent(this.OnError, ex);
            }
        }
        finally
        {
            loopCts?.Dispose();
        }

        if (socket is not null)
        {
            socket.Dispose();
            this.StopKeepAlive();

            // Keep the transport's reason (for example the server's close status) so in-flight requests can see why.
            NetworkException disconnectEx = cause is null
                ? new("The WebSocket session was disconnected.")
                : new("The WebSocket session was disconnected.", cause);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Disconnected))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Disconnected, new DiagnosticLog("SDK.WebSocketSession:Disconnect", "disconnected"));
            }
            this.DispatchPendingDisconnect(disconnectEx);

            // #393: a socket that never reached OnConnected (a failed/timed-out/refused connect
            // attempt) must not raise OnDisconnected — an app has no matching OnConnected to pair it
            // with, and during an outage every failed retry would otherwise raise one, making "one
            // OnDisconnected per real transport close" not a guarantee callers can build on.
            if (raiseDisconnected)
            {
                this.RaiseDisconnected(this.OnDisconnected, disconnectEx);
            }
        }

        // The ConnectCallback invoker (if any) is tied to this connection's socket; dispose it unconditionally
        // here — after the socket — so it is never leaked, including when the socket was already cleared.
        invoker?.Dispose();

        if (waitForLoop && loopTask is { IsCompleted: false })
        {
            try
            {
                await loopTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    this.DispatchEvent(this.OnError, ex);
                }
            }
        }
    }

    /// <summary>
    /// Sends raw binary data synchronously.
    /// </summary>
    [UnsupportedOSPlatform("browser")]
    public void Send(ReadOnlySpan<byte> data, bool encrypt = true) => _sender.Send(data, encrypt);

    /// <inheritdoc/>
    public override async Task SendAsync(IPacket packet, CancellationToken ct = default)
        => await this.SendAsync(packet, this.State.EncryptionEnabled, ct).ConfigureAwait(false);

    /// <inheritdoc/>
    public override async Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        _ = this.StampSequenceId(packet);

        BufferLease lease = SerializeToLease(packet);
        bool sent = await _sender.SendAsync(lease, encrypt, ct).ConfigureAwait(false);

        if (!sent)
        {
            // The sender reports a send the caller cancelled as "not sent"; that is the caller's cancellation, not a
            // network failure.
            ct.ThrowIfCancellationRequested();
            throw new NetworkException("Failed to send WebSocket packet: the frame was not delivered to the socket.");
        }
    }

    /// <inheritdoc/>
    public override async Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
    {
        if (!await _sender.SendAsync(payload, encrypt, ct).ConfigureAwait(false))
        {
            // As for a packet: the caller's cancellation surfaces as such, any other undelivered frame as a failure.
            ct.ThrowIfCancellationRequested();
            throw new NetworkException("Failed to send WebSocket payload: the frame was not delivered to the socket.");
        }
    }

    internal override bool DeliversRekeyReliably => true;

    internal override async Task SendThenSwitchAsync(IPacket packet, Action afterWrite, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(packet);
        _ = this.StampSequenceId(packet);

        BufferLease lease = SerializeToLease(packet);
        if (!await _sender.SendThenAsync(lease, this.State.EncryptionEnabled, afterWrite, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            throw new NetworkException("Failed to send WebSocket packet: the frame was not delivered to the socket.");
        }
    }

    /// <inheritdoc/>
    public override void ResetSequenceCounters()
    {
        _sender.Sequence.Reset();
        _reader.Sequence.Reset();
    }

    /// <inheritdoc/>
    /// <remarks>Waits for the receive loop to finish, which the public <see cref="DisconnectAsync"/> does not.</remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose",
        Justification = "Replaces the base disconnect (DisconnectAsync) with one that also waits for the receive loop.")]
    protected override async ValueTask DisposeAsyncCore()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        this.MarkIntentionalDisconnect();
        this.StopKeepAlive();

        await _connectionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.DisconnectInternalAsync(waitForLoop: true).ConfigureAwait(false);
        }
        finally
        {
            _ = _connectionLock.Release();
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }

        // Disposal is an application decision: the OnDisconnected raised below must not
        // start an auto-reconnect loop against a disposed session.
        this.MarkIntentionalDisconnect();
        this.StopKeepAlive();
        _ = this.DisconnectInternalAsync();
        _sender.Dispose();
        _reader.Dispose();
    }

    /// <inheritdoc/>
    private protected override async Task FaultFromKeepAliveAsync(Exception ex)
    {
        this.DispatchEvent(this.OnError, ex);
        await this.DisconnectInternalAsync(waitForLoop: true, raiseDisconnected: true, cause: ex).ConfigureAwait(false);
    }

    #endregion APIs

    #region Private

    private static string NormalizeWebSocketPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        string normalized = path.Trim();
        return normalized[0] == '/' ? normalized : "/" + normalized;
    }

    private void HandleError(Exception ex, ClientWebSocket? originatingSocket = null)
    {
        if (originatingSocket is not null && !ReferenceEquals(Volatile.Read(ref _socket), originatingSocket))
        {
            return;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.TransportError))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Session.TransportError, new DiagnosticLog("SDK.WebSocketSession:HandleError", "transport-error", ex));
        }
        this.DispatchEvent(this.OnError, ex);
        // Do not go through the public DisconnectAsync() path — that marks the disconnect as
        // intentional (app-initiated), which would suppress auto-reconnect for what is actually
        // an unexpected fault.
        _ = this.DisconnectInternalAsync(expectedSocket: originatingSocket, raiseDisconnected: !this.IsDisconnectSuppressed, cause: ex);
    }

    private void HandleReceiveMessage([Borrowed] IBufferLease lease)
    {
        try
        {
            this.DispatchPendingMessage(lease);
            this.DispatchLeaseEvent(this.OnMessageReceived, lease);

            if (this.OnMessageAsync is { } asyncHandler)
            {
                lease.Retain();

                this.DispatchToThread(() =>
                {
                    Task dispatchTask;
                    try
                    {
                        dispatchTask = asyncHandler(lease.Memory);
                    }
                    catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                    {
                        lease.Dispose();
                        this.DispatchEvent(this.OnError, ex);
                        return;
                    }

                    if (dispatchTask.IsCompletedSuccessfully)
                    {
                        lease.Dispose();
                    }
                    else
                    {
                        _ = dispatchTask.ContinueWith(static (task, state) =>
                        {
                            if (state is not Tuple<WebSocketSession, IBufferLease> payload)
                            {
                                return;
                            }

                            WebSocketSession self = payload.Item1;
                            IBufferLease retained = payload.Item2;
                            try
                            {
                                if (task.Exception?.GetBaseException() is Exception ex)
                                {
                                    self.DispatchEvent(self.OnError, ex);
                                }
                            }
                            finally
                            {
                                retained.Dispose();
                            }
                        }, Tuple.Create(this, lease), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                });
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            this.DispatchEvent(this.OnError, ex);
        }
    }

    #endregion Private
}
