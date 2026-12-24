using System;
using System.Net;
using System.Net.Sockets;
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
using Nalix.SDK.Transport.Internal.Tcp;

namespace Nalix.SDK.Transport;

/// <summary>
/// Provides a TCP transport session built on <see cref="TcpFrameReader"/> and <see cref="TcpFrameSender"/>.
/// </summary>
[UnsupportedOSPlatform("browser")]
public class TcpSession : TransportSession
{
    #region Fields

    // Low-level components for reading and sending frames
    private readonly TcpFrameSender _sender;
    private readonly TcpFrameReader _reader;

#pragma warning disable CA2213 // Never allocates an OS WaitHandle; left undisposed so callers queued on it when the session is disposed still get it and finish.
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
#pragma warning restore CA2213
    private readonly Lock _connectCoalesceLock = new();
#pragma warning disable CA2213 // Disposed through Interlocked.Exchange locals inside DisconnectInternalAsync/Dispose(bool).
    private Socket? _socket;
    private Socket? _faultedSocket;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
#pragma warning restore CA2213
    private Task? _connectingTask;
    private string? _connectingHost;
    private ushort _connectingPort;
    private int _disposed;

    #endregion Fields

    #region Properties

    /// <summary>Gets the fixed framing header size in bytes.</summary>
    public const int HeaderSize = 2;

    /// <inheritdoc/>
    public override TransportOptions Options { get; }


    /// <inheritdoc/>
    public override bool IsConnected => _socket?.Connected == true && Volatile.Read(ref _disposed) == 0;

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

    /// <summary>Initializes a new instance of the <see cref="TcpSession"/> class.</summary>
    /// <param name="options">The transport options for this session.</param>
    /// <param name="state">An optional shared runtime state instance.</param>
    public TcpSession(TransportOptions options, SessionState? state = null) : base(state)
    {
        this.Options = options ?? throw new ArgumentNullException(nameof(options));

        // Force eager creation so the reconnect supervisor subscribes to OnDisconnected
        // before any disconnect can occur — lazy creation on first RequestAsync failure
        // would miss the very disconnect it needs to react to.
        _ = this.ReconnectSupervisor;

        // Initialize frame helpers with a factory to get the latest socket instance
        _sender = new TcpFrameSender(() => _socket!, options, this.State, this.HandleError);
        _reader = new TcpFrameReader(() => _socket!, options, this.State, this.HandleReceiveMessage, this.HandleError);
    }

    #endregion Constructor

    #region APIs

    /// <inheritdoc/>
    public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, nameof(TcpSession));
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, nameof(TcpSession));
        ct.ThrowIfCancellationRequested();

        string effectiveHost = string.IsNullOrWhiteSpace(host) ? this.Options.Address : host;
        ushort effectivePort = port ?? this.Options.Port;

        return this.ConnectCoreAsync(effectiveHost, effectivePort, raiseConnected: false, ct);
    }

    private async Task ConnectCoreAsync(string effectiveHost, ushort effectivePort, bool raiseConnected, CancellationToken ct)
    {
        this.RememberConnectEndpoint(effectiveHost, effectivePort);

        await _connectionLock.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) == 1)
        {
            // Disposed while this call waited for the lock: do not open a connection on a disposed session.
            _ = _connectionLock.Release();
            throw new ObjectDisposedException(nameof(TcpSession));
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

            // Initialize socket with IPv6/DualStack support (or parsed literal family) and NoDelay to reduce latency
            _socket = CreateTcpSocket(effectiveHost, this.Options.NoDelay, this.Options.BufferSize);

            using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (this.Options.ConnectTimeoutMillis > 0)
            {
                connectCts.CancelAfter(TimeSpan.FromMilliseconds(this.Options.ConnectTimeoutMillis));
            }

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Connecting))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Connecting, new DiagnosticLog("SDK.TcpSession:Connect", $"connecting host={effectiveHost} port={effectivePort} timeout-ms={this.Options.ConnectTimeoutMillis}"));
            }
            await _socket.ConnectAsync(effectiveHost, effectivePort, connectCts.Token).ConfigureAwait(false);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Connected))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Connected, new DiagnosticLog("SDK.TcpSession:Connect", $"connected host={effectiveHost} port={effectivePort}"));
            }

            if (_socket.LocalEndPoint is IPEndPoint localEp)
            {
                this.State.LocalPort = localEp.Port;
            }

            connected = true;
            if (raiseConnected)
            {
                this.DispatchEvent(this.OnConnected);
            }

            // Start background worker for reading frames
            _loopCts = new CancellationTokenSource();

            _loopTask = Task.Factory.StartNew(() => _reader.ReceiveLoopAsync(_loopCts.Token),
                _loopCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            this.KeepAlive.StartIfEnabled();
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            await this.DisconnectInternalAsync(waitForLoop: true, raiseDisconnected: connected || !raiseConnected).ConfigureAwait(false);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.ConnectFailed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.ConnectFailed, new DiagnosticLog("SDK.TcpSession:Connect", $"connect-failed host={effectiveHost} port={effectivePort}", ex));
            }
            this.DispatchEvent(this.OnError, ex);
            throw new NetworkException($"Connection failed: {ex.Message}", ex);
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

    /// <summary>
    /// Connects to the configured remote endpoint and injects a Proxy Protocol V2 header upon connection.
    /// Used primarily for testing and spoofing client IP addresses.
    /// </summary>
    public async Task ConnectWithProxyAsync(byte[] proxyProtocolV2, string? host = null, ushort? port = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proxyProtocolV2);

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, nameof(TcpSession));

        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        await _connectionLock.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) == 1)
        {
            // Disposed while this call waited for the lock: do not open a connection on a disposed session.
            _ = _connectionLock.Release();
            throw new ObjectDisposedException(nameof(TcpSession));
        }

        bool connected = false;

        try
        {
            string effectiveHost = string.IsNullOrWhiteSpace(host) ? this.Options.Address : host;
            ushort effectivePort = port ?? this.Options.Port;

            if (_socket is not null || _loopCts is not null || _loopTask is not null)
            {
                await this.DisconnectInternalAsync(waitForLoop: true, raiseDisconnected: false).ConfigureAwait(false);
            }

            // Sequence counters are not reset here: a resume continues them, and a full handshake resets them.

            // Initialize socket with IPv6/DualStack support (or parsed literal family) and NoDelay to reduce latency
            _socket = CreateTcpSocket(effectiveHost, this.Options.NoDelay, this.Options.BufferSize);

            using CancellationTokenSource connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (this.Options.ConnectTimeoutMillis > 0)
            {
                connectCts.CancelAfter(TimeSpan.FromMilliseconds(this.Options.ConnectTimeoutMillis));
            }

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Connecting))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Connecting, new DiagnosticLog("SDK.TcpSession:Connect", $"connecting host={effectiveHost} port={effectivePort} timeout-ms={this.Options.ConnectTimeoutMillis} proxy-v2=true"));
            }
            await _socket.ConnectAsync(effectiveHost, effectivePort, connectCts.Token).ConfigureAwait(false);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Connected))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Connected, new DiagnosticLog("SDK.TcpSession:Connect", $"connected host={effectiveHost} port={effectivePort} proxy-v2=true"));
            }

            if (_socket.LocalEndPoint is IPEndPoint localEp)
            {
                this.State.LocalPort = localEp.Port;
            }

            // Inject Proxy Protocol V2 header if configured before triggering connected events
            int proxySent = 0;
            while (proxySent < proxyProtocolV2.Length)
            {
                int sentBytes = await _socket.SendAsync(proxyProtocolV2.AsMemory(proxySent), SocketFlags.None, connectCts.Token).ConfigureAwait(false);
                if (sentBytes == 0)
                {
                    throw new System.IO.IOException("Proxy Protocol V2 header transfer closed unexpectedly.");
                }

                proxySent += sentBytes;
            }

            connected = true;
            this.DispatchEvent(this.OnConnected);

            // Start background worker for reading frames
            _loopCts = new CancellationTokenSource();

            _loopTask = Task.Factory.StartNew(() => _reader.ReceiveLoopAsync(_loopCts.Token),
                _loopCts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            this.KeepAlive.StartIfEnabled();
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            await this.DisconnectInternalAsync(waitForLoop: true, raiseDisconnected: connected).ConfigureAwait(false);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.ConnectFailed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.ConnectFailed, new DiagnosticLog("SDK.TcpSession:Connect", $"connect-failed host={(string.IsNullOrWhiteSpace(host) ? this.Options.Address : host)} port={port ?? this.Options.Port} proxy-v2=true", ex));
            }
            this.DispatchEvent(this.OnError, ex);
            throw new NetworkException($"Connection failed: {ex.Message}", ex);
        }
        finally
        {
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
            await this.DrainOutputAsync().ConfigureAwait(false);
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

    // What a send already reported as sent reaches the socket before an intentional disconnect shuts it down.
    private Task DrainOutputAsync()
        => Volatile.Read(ref _socket) is { } socket ? _sender.DrainAsync(socket) : Task.CompletedTask;

    private async Task DisconnectInternalAsync(Socket? expectedSocket = null, bool waitForLoop = false, bool raiseDisconnected = true, Exception? cause = null)
    {
        Socket? socket;
        CancellationTokenSource? loopCts;
        Task? loopTask;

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
        }
        else
        {
            loopCts = Interlocked.Exchange(ref _loopCts, null);
            loopTask = Interlocked.Exchange(ref _loopTask, null);
            socket = Interlocked.Exchange(ref _socket, null);
        }

        try
        {
#pragma warning disable CA1849 // DisconnectInternalAsync is synchronous teardown; callers cannot await CancelAsync without changing API shape.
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
            try
            {
                if (socket.Connected)
                {
                    socket.Shutdown(SocketShutdown.Both);
                }
            }
            catch (SocketException ex)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    this.DispatchEvent(this.OnError, ex);
                }
            }
            catch (ObjectDisposedException ex)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    this.DispatchEvent(this.OnError, ex);
                }
            }

            socket.Dispose();
            this.KeepAlive.Stop();

            // Keep the transport's reason (a reset, a keepalive failure) so OnDisconnected and in-flight requests can see why.
            NetworkException disconnectEx = cause is null
                ? new("The TCP session was disconnected.")
                : new("The TCP session was disconnected.", cause);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.Disconnected))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Session.Disconnected, new DiagnosticLog("SDK.TcpSession:Disconnect", $"disconnected notified={raiseDisconnected}"));
            }
            this.DispatchPendingDisconnect(disconnectEx);

            if (raiseDisconnected)
            {
                this.RaiseDisconnected(this.OnDisconnected, disconnectEx);
            }
        }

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
    /// Sends raw binary data synchronously (zero-allocation friendly for native).
    /// </summary>
    /// <remarks>The frame is with the socket when the call returns: a synchronous send is not held in the output.</remarks>
    public void Send(ReadOnlySpan<byte> data, bool encrypt = true) => _sender.Send(data, encrypt);

    /// <inheritdoc/>
    public override void ResetSequenceCounters()
    {
        _sender.Sequence.Reset();
        _reader.Sequence.Reset();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The task completes when the frame is with the socket, or in the bounded output of the session behind a write that
    /// is in progress. <see cref="DisconnectAsync"/> and disposal let that output run empty, for at most a second,
    /// before they close the socket.
    /// </remarks>
    public override async Task SendAsync(IPacket packet, CancellationToken ct = default)
        => await this.SendAsync(packet, this.State.EncryptionEnabled, ct).ConfigureAwait(false);

    /// <summary>Sends a packet asynchronously with an optional encryption override.</summary>
    /// <param name="packet">The packet to serialize and send.</param>
    /// <param name="encrypt">A value that overrides packet encryption when provided.</param>
    /// <param name="ct">The token to observe while sending.</param>
    /// <remarks>Completes as described on <see cref="SendAsync(IPacket, CancellationToken)"/>.</remarks>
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
            throw new NetworkException("Failed to send TCP packet: the frame was not delivered to the socket.");
        }
    }

    /// <inheritdoc/>
    /// <remarks>Completes as described on <see cref="SendAsync(IPacket, CancellationToken)"/>.</remarks>
    public override async Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
    {
        if (!await _sender.SendAsync(payload, encrypt, ct).ConfigureAwait(false))
        {
            // As for a packet: the caller's cancellation surfaces as such, any other undelivered frame as a failure.
            ct.ThrowIfCancellationRequested();
            throw new NetworkException("Failed to send TCP payload: the frame was not delivered to the socket.");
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
            throw new NetworkException("Failed to send TCP packet: the frame was not delivered to the socket.");
        }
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
        this.KeepAlive.Stop();

        await _connectionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.DrainOutputAsync().ConfigureAwait(false);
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
        this.KeepAlive.Stop();

        // Dispose() may be the last thing its caller does, so it waits for the drain itself; with nothing held, as
        // ever, it does not wait at all.
        _ = this.DrainOutputAsync().Wait(TcpOutput.DrainTimeoutMs);
        _ = this.DisconnectInternalAsync();
        _sender.Dispose();
        _reader.Dispose();
    }

    /// <inheritdoc/>
    internal override async Task FaultFromKeepAliveAsync(Exception ex)
    {
        this.DispatchEvent(this.OnError, ex);
        await this.DisconnectInternalAsync(waitForLoop: true, raiseDisconnected: true, cause: ex).ConfigureAwait(false);
    }

    #endregion APIs

    #region Private

    private static Socket CreateTcpSocket(string host, bool noDelay, int bufferSize)
    {
        Socket socket = IPAddress.TryParse(host, out IPAddress? ip)
            ? new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = noDelay }
            : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = noDelay };

        // TransportOptions.BufferSize is documented as the socket send and receive buffer size (the server applies its
        // own the same way); set it before connecting, while the receive window can still be negotiated from it.
        socket.SendBufferSize = bufferSize;
        socket.ReceiveBufferSize = bufferSize;
        return socket;
    }

    private void HandleError(Exception ex, Socket? originatingSocket = null)
    {
        if (originatingSocket is not null && !ReferenceEquals(Volatile.Read(ref _socket), originatingSocket))
        {
            return;
        }

        // One report for a socket: the reader and a writer meet the same broken connection at the same time, and both
        // get past the check above before either has taken the socket away.
        if (originatingSocket is not null && ReferenceEquals(Interlocked.Exchange(ref _faultedSocket, originatingSocket), originatingSocket))
        {
            return;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Session.TransportError))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Session.TransportError, new DiagnosticLog("SDK.TcpSession:HandleError", "transport-error", ex));
        }
        try
        {
            this.DispatchEvent(this.OnError, ex);
        }
        finally
        {
            // In a finally: the socket is already marked as reported, so a handler that throws would otherwise leave
            // nobody to disconnect it.
            // Do not go through the public DisconnectAsync() path — that marks the disconnect as
            // intentional (app-initiated), which would suppress auto-reconnect for what is actually
            // an unexpected fault.
            _ = this.DisconnectInternalAsync(expectedSocket: originatingSocket, raiseDisconnected: !this.IsDisconnectSuppressed, cause: ex);
        }
    }

    /// <summary>
    /// Handles messages received by <see cref="TcpFrameReader"/>.
    /// </summary>
    private void HandleReceiveMessage([Borrowed] IBufferLease lease)
    {
        try
        {
            // Direct synchronous dispatch (hot path for benchmarks)
            this.DispatchPendingMessage(lease);
            this.DispatchLeaseEvent(this.OnMessageReceived, lease);

            // Concurrent asynchronous dispatch
            this.DispatchAsyncMessage(this.OnMessageAsync, lease, this.OnError);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            this.DispatchEvent(this.OnError, ex);
        }
    }

    #endregion Private
}
