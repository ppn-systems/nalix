// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.Pooling;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security.Datagram;
using Nalix.Codec.Transforms;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Transport;

/// <summary>
/// Client side of a Nalix Datagram Protocol session (NDP over UDP). It obtains a ticket over an established
/// stream session (TCP or WebSocket), derives its own keys from the stream session secret and then runs on UDP
/// alone: closing the stream afterwards does not affect it.
/// </summary>
/// <remarks>
/// Every datagram is sealed with ChaCha20-Poly1305 by the session, so frames are not encrypted a second time;
/// the <c>encrypt</c> arguments of the <see cref="TransportSession"/> send methods are ignored.
/// </remarks>
[UnsupportedOSPlatform("browser")]
public sealed class DatagramSession : TransportSession
{
    private const int SendBatchSize = 8;

    private readonly TransportSession _stream;
    private readonly Lock _engineLock = new();
#pragma warning disable CA2213 // Never allocates an OS WaitHandle; left undisposed so callers queued on it when the session is disposed still get it and finish.
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
#pragma warning restore CA2213
    private readonly byte[] _sendBuffer = new byte[DatagramEngine.MaxDatagramSize];
    private readonly Lock _sendLock = new();
    private readonly Lock _dispatchLock = new();
    private List<(BufferLease Message, DeliveryMethod Method, byte Channel)> _deliveries = [];
    private List<(BufferLease Message, DeliveryMethod Method, byte Channel)> _dispatching = [];
    private int _dispatchRequested;

    private Socket? _socket;
    private DatagramEngine? _engine;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private Timer? _timer;
    private long _timerDue = long.MaxValue;
    private int _flushRequested;
    private TaskCompletionSource? _established;
    private Exception? _closeError;

    // Why the current connection is ending: set under the engine lock when its teardown is scheduled. What the engine
    // delivers from then on is released and not handed out.
    private Exception? _endReason;
    private int _disposed;

    /// <summary>
    /// Initializes a datagram session bound to an established stream session.
    /// </summary>
    /// <param name="stream">The stream session that requests the ticket; its handshake must be complete.</param>
    public DatagramSession(TransportSession stream) : base(stream?.State) => _stream = stream ?? throw new ArgumentNullException(nameof(stream));

    /// <inheritdoc/>
    public override TransportOptions Options => _stream.Options;

    /// <inheritdoc/>
    public override bool IsConnected
    {
        get
        {
            lock (_engineLock)
            {
                return _engine is { State: DatagramEngineState.Established };
            }
        }
    }

    /// <summary>Gets the ticket of the current session, once connected.</summary>
    public DatagramTicketInfo? Ticket { get; private set; }

    /// <summary>Gets the session statistics, or <see langword="null"/> when not connected.</summary>
    public string? EngineReport
    {
        get
        {
            lock (_engineLock)
            {
                return _engine?.GenerateReport();
            }
        }
    }

    internal override bool HasDirectPendingDispatch => true;

    internal override bool SupportsAutoReconnect => false;

    /// <inheritdoc/>
    public override event EventHandler? OnConnected;

    /// <inheritdoc/>
    public override event EventHandler<Exception>? OnDisconnected;

    /// <inheritdoc/>
    public override event EventHandler<IBufferLease>? OnMessageReceived;

    /// <inheritdoc/>
    public override event EventHandler<Exception>? OnError;

    /// <summary>
    /// Requests a ticket over the stream session, opens the UDP socket and waits until the server authenticated
    /// the first datagram.
    /// </summary>
    /// <param name="host">The UDP host; defaults to the stream session's address.</param>
    /// <param name="port">The UDP port; defaults to the port in the ticket.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    /// <exception cref="NetworkException">The ticket was refused, or the session could not be established in time.</exception>
    public override async Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        await _connectionLock.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref _disposed) == 1)
        {
            // Disposed while this call waited for the lock: do not open a connection on a disposed session.
            _ = _connectionLock.Release();
            throw new ObjectDisposedException(this.GetType().FullName);
        }
        try
        {
            this.Teardown(raiseDisconnected: false);

            DatagramTicketInfo ticket = await this.RequestTicketAsync(ct).ConfigureAwait(false);
            this.Ticket = ticket;

            IPAddress[] addresses = await Dns.GetHostAddressesAsync(string.IsNullOrWhiteSpace(host) ? this.Options.Address : host, ct).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new NetworkException($"Could not resolve host: {host ?? this.Options.Address}");
            }

            IPEndPoint remote = new(addresses[0], port ?? ticket.Port);
            Socket socket = new(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                TrySetDontFragment(socket);
                await socket.ConnectAsync(remote, ct).ConfigureAwait(false);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            Span<byte> nonce = stackalloc byte[DatagramKeySchedule.TicketNonceSize];
            _ = BitConverter.TryWriteBytes(nonce, (ulong)ticket.Nonce);
            _ = BitConverter.TryWriteBytes(nonce[8..], (ulong)(ticket.Nonce >> 64));
#pragma warning disable CA2000 // Ownership passes to the engine, which disposes it.
            ChaCha20Poly1305DatagramProtection protection = ChaCha20Poly1305DatagramProtection.Create(this.State.Secret, ticket.ConnectionId, nonce, isServer: false);
#pragma warning restore CA2000
            nonce.Clear();

            DatagramEngineOptions options = new()
            {
                ChannelCount = ticket.ChannelCount,
                IdleTimeoutMs = ticket.IdleTimeoutMs,
                MaxMessageSize = ticket.MaxMessageSize,
                ReceiveBufferBytes = ticket.ReceiveBufferBytes,
                ChannelReceiveBufferBytes = ticket.ChannelReceiveBufferBytes,
            };

            // The engine requires one channel's send queue to hold a whole message. The server may allow messages
            // above the default queue size (its own options size its queue for them), so grow the queue to match.
            options.SendQueueBytesPerChannel = Math.Max(options.SendQueueBytesPerChannel, ticket.MaxMessageSize);

            TaskCompletionSource established = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_engineLock)
            {
                _socket = socket;
                _closeError = null;
                _endReason = null;
                _established = established;
                _engine = new DatagramEngine(
                    options, new DatagramPeerLimits(ticket.ReceiveBufferBytes, ticket.ChannelReceiveBufferBytes),
                    protection, ticket.ConnectionId, isServer: false, new EngineHandler(this), DatagramEngine.NowMicros());
                _timer = new Timer(static state => ((DatagramSession)state!).OnTimer(), this, Timeout.Infinite, Timeout.Infinite);
                _loopCts = new CancellationTokenSource();
                CancellationToken token = _loopCts.Token;
                _loopTask = Task.Factory.StartNew(() => this.ReceiveLoop(socket, token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }

            this.Flush();

            // The first datagram must authenticate within the ticket lifetime.
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, (int)ticket.ExpiresInSeconds)));
            try
            {
                await established.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new NetworkException("The datagram session was not established before the ticket expired.");
            }

            this.DispatchEvent(this.OnConnected);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            this.Teardown(raiseDisconnected: false);
            this.DispatchEvent(this.OnError, ex);
            throw ex as NetworkException ?? new NetworkException($"Datagram session failed: {ex.Message}", ex);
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
            lock (_engineLock)
            {
                if (_engine is { State: < DatagramEngineState.Draining } engine)
                {
                    long now = DatagramEngine.NowMicros();
                    engine.Close(DatagramCloseCode.NoError, null, now);
                    this.SendAllLocked(now);
                }
            }

            this.Teardown(raiseDisconnected: true);
        }
        finally
        {
            _ = this.ConsumeIntentionalDisconnect();
            _ = _connectionLock.Release();
        }
    }

#pragma warning disable RS0026 // Overrides of the TransportSession contract; the overload set is inherited.
    /// <inheritdoc/>
    public override Task SendAsync(IPacket packet, CancellationToken ct = default)
        => this.SendAsync(packet, DeliveryMethod.ReliableOrdered, 0, ct);

    /// <inheritdoc/>
    public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        => this.SendAsync(packet, DeliveryMethod.ReliableOrdered, 0, ct);

    /// <inheritdoc/>
    public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        this.Send(payload.Span, DeliveryMethod.ReliableOrdered, 0);
        return Task.CompletedTask;
    }
#pragma warning restore RS0026

#pragma warning disable RS0026 // DeliveryMethod has no conversion to bool?, so the inherited overloads stay unambiguous.
    /// <summary>
    /// Sends a packet with a delivery method on a channel.
    /// </summary>
    /// <param name="packet">The packet.</param>
    /// <param name="method">The delivery method.</param>
    /// <param name="channel">The channel, below the ticket's channel count.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    /// <returns>A task that completes once the packet is queued.</returns>
    /// <exception cref="NetworkException">The session is closed, the packet is too large for the method, or the queue is full.</exception>
    public Task SendAsync(IPacket packet, DeliveryMethod method, byte channel = 0, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        ct.ThrowIfCancellationRequested();

        _ = this.StampSequenceId(packet);
        using BufferLease lease = BufferLease.Rent(packet.Length);
        lease.CommitLength(packet.Serialize(lease.SpanFull));
        this.Send(lease.Span, method, channel);
        return Task.CompletedTask;
    }
#pragma warning restore RS0026

    /// <summary>
    /// Sends a packet reliably and completes when the server acknowledged every fragment of it.
    /// </summary>
    /// <returns><see langword="true"/> when acknowledged; <see langword="false"/> when the session closed first.</returns>
    public Task<bool> SendWithReceiptAsync(IPacket packet, DeliveryMethod method = DeliveryMethod.ReliableOrdered, byte channel = 0)
    {
        ArgumentNullException.ThrowIfNull(packet);

        _ = this.StampSequenceId(packet);
        using BufferLease lease = BufferLease.Rent(packet.Length);
        lease.CommitLength(packet.Serialize(lease.SpanFull));

        Task<bool> receipt;
        lock (_engineLock)
        {
            DatagramEngine engine = _engine ?? throw new NetworkException("The datagram session is not connected.");
            long now = DatagramEngine.NowMicros();
            receipt = engine.TrySendWithReceipt(lease.Span, method, channel, 0, now)
                ?? throw new NetworkException($"The packet ({lease.Length} bytes) is too large for {method} or the send queue is full.");
        }

        this.Flush();
        return receipt;
    }

    /// <inheritdoc/>
    /// <remarks>Datagram frames carry no stream sequence numbers; nothing to reset.</remarks>
    public override void ResetSequenceCounters()
    {
    }

    /// <inheritdoc/>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2215:Dispose methods should call base class dispose",
        Justification = "Replaces the base disconnect (DisconnectAsync) with one that also waits for the receive loop.")]
    protected override async ValueTask DisposeAsyncCore()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        this.MarkIntentionalDisconnect();
        await _connectionLock.WaitAsync().ConfigureAwait(false);
        Task? loopTask;
        try
        {
            lock (_engineLock)
            {
                loopTask = _loopTask;
                if (_engine is { State: < DatagramEngineState.Draining } engine)
                {
                    long now = DatagramEngine.NowMicros();
                    engine.Close(DatagramCloseCode.NoError, null, now);
                    this.SendAllLocked(now);
                }
            }

            this.Teardown(raiseDisconnected: true);
        }
        finally
        {
            _ = this.ConsumeIntentionalDisconnect();
            _ = _connectionLock.Release();
        }

        if (loopTask is { IsCompleted: false })
        {
            try
            {
                await loopTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
            }
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
        {
            return;
        }

        this.MarkIntentionalDisconnect();
        this.Teardown(raiseDisconnected: true);
    }

    private async Task<DatagramTicketInfo> RequestTicketAsync(CancellationToken ct)
    {
        using PacketScope<DatagramTicket> scope = PacketFactory<DatagramTicket>.Acquire();
        DatagramTicket request = scope.Value;
        request.InitializeRequest();

        // 0 means no timeout (TransportOptions.ConnectTimeoutMillis); only a real timeout gets the 1 s floor.
        RequestOptions options = RequestOptions.Default
            .WithTimeout(this.Options.ConnectTimeoutMillis > 0 ? Math.Max(1_000, this.Options.ConnectTimeoutMillis) : 0)
            .WithEncrypt(this.State.EncryptionEnabled);

        using DatagramTicket response = await _stream.RequestAsync<DatagramTicket>(
            request,
            options,
            static r => r.Stage == DatagramTicketStage.RESPONSE,
            ct).ConfigureAwait(false);

        if (response.Reason != ProtocolReason.NONE || !response.Validate(out _))
        {
            throw new NetworkException($"The server refused the datagram ticket: {response.Reason}.");
        }

        return response.ToTicketInfo();
    }

    private void Send(ReadOnlySpan<byte> frame, DeliveryMethod method, byte channel)
    {
        lock (_engineLock)
        {
            DatagramEngine engine = _engine ?? throw new NetworkException("The datagram session is not connected.");
            long now = DatagramEngine.NowMicros();
            if (!engine.TrySend(frame, method, channel, 0, now))
            {
                throw new NetworkException(engine.State >= DatagramEngineState.Draining
                    ? "The datagram session is closed."
                    : $"The frame ({frame.Length} bytes) is too large for {method} or the send queue of channel {channel} is full.");
            }
        }

        this.Flush();
    }

    /// <summary>
    /// Receives on the session's own long-running thread with blocking calls: one socket, one reader, so a
    /// datagram goes from the kernel straight to the engine, without the hop from the socket engine's thread to
    /// the thread pool an awaited receive takes (about a sixth of a loopback round trip). Teardown cancels
    /// <paramref name="ct"/> and then closes the socket, which ends the blocked call.
    /// </summary>
    private void ReceiveLoop(Socket socket, CancellationToken ct)
    {
        byte[] buffer = GC.AllocateUninitializedArray<byte>(DatagramEngine.MaxDatagramSize + 1);
        while (!ct.IsCancellationRequested)
        {
            int received;
            try
            {
                received = socket.Receive(buffer, SocketFlags.None);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                return; // The socket was closed under the blocked call.
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.MessageSize)
            {
                continue; // ICMP errors are not authenticated: ignore them.
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                Exception? thrown = this.ReportError(this.OnError, ex);
                this.Teardown(raiseDisconnected: !this.IsDisconnectSuppressed, ex, thrown);
                return;
            }

            lock (_engineLock)
            {
                if (_engine is not { } engine)
                {
                    return;
                }

                long now = DatagramEngine.NowMicros();
                if (engine.Receive(buffer.AsSpan(0, received), from: null, now) && engine.State == DatagramEngineState.Established)
                {
                    _ = _established?.TrySetResult();
                }
            }

            // Deliver first, then send: what the datagram calls for (an ACK, mostly) would otherwise cost the
            // application a socket send before it sees the message, and a reply the handler queues goes out in
            // the same flush.
            this.DispatchDeliveries();
            this.Flush();
        }
    }

    private void OnTimer()
    {
        lock (_engineLock)
        {
            if (_engine is not { } engine)
            {
                return;
            }

            _timerDue = long.MaxValue;
            long now = DatagramEngine.NowMicros();
            engine.OnTimer(now);
        }

        this.Flush();
        this.DispatchDeliveries();
    }

    /// <summary>
    /// Sends what the engine produces outside the engine lock, so a slow socket never blocks the receive loop.
    /// One thread drains at a time (the send lock keeps the packet-number order); a thread that finds the drain
    /// busy leaves a request that the draining thread picks up before it returns. Must not be called under the
    /// engine lock.
    /// </summary>
    private void Flush()
    {
        _ = Interlocked.Exchange(ref _flushRequested, 1);

        // Re-check after leaving: a request made while this thread was finishing would otherwise be lost.
        while (Volatile.Read(ref _flushRequested) == 1 && _sendLock.TryEnter())
        {
            try
            {
                while (Interlocked.Exchange(ref _flushRequested, 0) == 1)
                {
                    this.Drain();
                }
            }
            finally
            {
                _sendLock.Exit();
            }
        }
    }

    /// <summary>Polls the engine in batches under its lock and sends each batch after releasing it.</summary>
    private void Drain()
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SendBatchSize * DatagramEngine.MaxDatagramSize);
        Span<int> lengths = stackalloc int[SendBatchSize];

        try
        {
            int count;
            do
            {
                count = 0;
                Socket socket;
                lock (_engineLock)
                {
                    if (_engine is not { } engine || _socket is null)
                    {
                        return;
                    }

                    socket = _socket;
                    long now = DatagramEngine.NowMicros();
                    while (count < SendBatchSize)
                    {
                        int length = engine.Poll(
                            buffer.AsSpan(count * DatagramEngine.MaxDatagramSize, DatagramEngine.MaxDatagramSize), now, out _);
                        if (length == 0)
                        {
                            break;
                        }

                        lengths[count++] = length;
                    }

                    this.ArmTimerLocked(engine, now);
                }

                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        _ = socket.Send(buffer.AsSpan(i * DatagramEngine.MaxDatagramSize, lengths[i]), SocketFlags.None);
                    }
                    catch (SocketException)
                    {
                        // Best effort: the engine retransmits what matters.
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            }
            while (count == SendBatchSize);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Moves the timer earlier when the engine needs it. Called under the engine lock.</summary>
    private void ArmTimerLocked(DatagramEngine engine, long now)
    {
        long next = engine.NextTimer;
        if (next != long.MaxValue && next < _timerDue)
        {
            _timerDue = next;
            _ = _timer?.Change(Math.Max(0, (next - now + 999) / 1000), Timeout.Infinite);
        }
    }

    /// <summary>
    /// Sends everything under the engine lock. Only for the CLOSE frame of <see cref="DisconnectAsync"/>, which must
    /// leave before the session is torn down.
    /// </summary>
    private void SendAllLocked(long now)
    {
        if (_engine is not { } engine || _socket is not { } socket)
        {
            return;
        }

        int length;
        while ((length = engine.Poll(_sendBuffer, now, out _)) > 0)
        {
            try
            {
                _ = socket.Send(_sendBuffer.AsSpan(0, length), SocketFlags.None);
            }
            catch (SocketException)
            {
                // Best effort: the engine retransmits what matters.
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }

    }

    /// <summary>
    /// Runs message and close handlers outside the engine lock, one thread at a time and in delivery order (the
    /// receive loop and the timer both call this). A thread that finds another dispatching leaves a request that
    /// the dispatching thread picks up before it returns.
    /// </summary>
    private void DispatchDeliveries()
    {
        _ = Interlocked.Exchange(ref _dispatchRequested, 1);

        // Re-check after leaving: a request made while this thread was finishing would otherwise be lost.
        while (Volatile.Read(ref _dispatchRequested) == 1 && _dispatchLock.TryEnter())
        {
            try
            {
                while (Interlocked.Exchange(ref _dispatchRequested, 0) == 1)
                {
                    this.DispatchBatch();
                }
            }
            finally
            {
                _dispatchLock.Exit();
            }
        }
    }

    /// <summary>Delivers what the engine produced so far. Called under the dispatch lock.</summary>
    private void DispatchBatch()
    {
        List<(BufferLease Message, DeliveryMethod Method, byte Channel)> batch;
        Exception? closed;
        Exception? thrown = null;
        bool connectFailed;
        bool ended;
        lock (_engineLock)
        {
            if (_deliveries.Count == 0 && _closeError is null)
            {
                return;
            }

            // Swap the two lists: no allocation per datagram.
            batch = _deliveries;
            _deliveries = _dispatching;
            _dispatching = batch;
            closed = _closeError;
            _closeError = null;

            // A close before the session was established fails the ConnectAsync waiting for it, with the close as
            // the reason; that call tears the engine down without OnDisconnected, as no OnConnected was raised.
            connectFailed = closed is not null && _established!.TrySetException(closed);
            ended = _endReason is not null;
        }

        foreach ((BufferLease message, DeliveryMethod _, byte _) in batch)
        {
            IBufferLease current = message;
            try
            {
                if (!ended && FramePipeline.TryProcessInbound(ref current, this.State.Secret.AsSpan(), this.Options.Algorithm, out _))
                {
                    this.DispatchPendingMessage(current);
                    this.DispatchLeaseEvent(this.OnMessageReceived, current);
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // An OnError handler that throws ends the session: there is nobody the exception could go on to.
                thrown = this.ReportError(this.OnError, ex);
                ended = thrown is not null;
            }
            finally
            {
                if (!ReferenceEquals(current, message))
                {
                    current.Dispose();
                }

                message.Dispose();
            }
        }

        batch.Clear();

        if ((closed ?? thrown) is { } reason && !connectFailed)
        {
            this.ScheduleTeardown(reason, isClose: closed is not null);
        }
    }

    /// <summary>
    /// Tears the session down on the thread pool, once per connection. A close the engine reported takes the place of
    /// another reason for as long as the teardown has not run.
    /// </summary>
    private void ScheduleTeardown(Exception reason, bool isClose)
    {
        lock (_engineLock)
        {
            bool scheduled = _endReason is not null;
            if (!scheduled || isClose)
            {
                _endReason = reason;
            }

            if (scheduled)
            {
                return;
            }
        }

        _ = Task.Run(this.RunScheduledTeardown);
    }

    private void RunScheduledTeardown()
    {
        Exception? reason;
        lock (_engineLock)
        {
            reason = _endReason;
        }

        // Null: ConnectAsync has replaced the connection this was meant for.
        if (reason is not null)
        {
            this.Teardown(raiseDisconnected: true, reason);
        }
    }

    /// <remarks><paramref name="thrown"/>, or else what an <see cref="OnDisconnected"/> handler throws, goes on at the end.</remarks>
    private void Teardown(bool raiseDisconnected, Exception? reason = null, Exception? thrown = null)
    {
        Socket? socket;
        CancellationTokenSource? cts;
        DatagramEngine? engine;
        lock (_engineLock)
        {
            socket = _socket;
            cts = _loopCts;
            engine = _engine;
            _socket = null;
            _loopCts = null;
            _loopTask = null;
            _engine = null;
            _timer?.Dispose();
            _timer = null;
            _timerDue = long.MaxValue;
            _ = _established?.TrySetCanceled();

            foreach ((BufferLease message, DeliveryMethod _, byte _) in _deliveries)
            {
                message.Dispose();
            }

            _deliveries.Clear();
        }

        cts?.Cancel();
        socket?.Dispose();
        engine?.Dispose();
        cts?.Dispose();

        if (socket is not null)
        {
            NetworkException error = reason is null
                ? new("The datagram session was disconnected.")
                : new("The datagram session was disconnected.", reason);

            // A torn-down engine can no longer answer anything, so fail in-flight requests even when the public
            // event is not raised (a reconnect over a live session), as the TCP and WebSocket sessions do.
            this.DispatchPendingDisconnect(error);
            if (raiseDisconnected)
            {
                thrown = this.RaiseDisconnected(this.OnDisconnected, error, thrown);
            }
        }

        Rethrow(thrown);
    }

    private static void TrySetDontFragment(Socket socket)
    {
        try
        {
            socket.DontFragment = true;
        }
        catch (SocketException)
        {
            // Probes may then be fragmented; the session still works.
        }
        catch (NotSupportedException)
        {
            // Same: the platform does not support the option for this socket.
        }
    }

    /// <summary>Collects engine output; runs under the engine lock.</summary>
    private sealed class EngineHandler(DatagramSession owner) : IDatagramEngineHandler
    {
        public void OnMessage(BufferLease message, DeliveryMethod method, byte channel)
            => owner._deliveries.Add((message, method, channel));

        public void OnClosed(DatagramCloseCode code, ulong applicationCode, string reason, bool remote)
        {
            if (code is DatagramCloseCode.NoError && !remote)
            {
                return; // Our own DisconnectAsync tears the session down.
            }

            owner._closeError = new NetworkException($"The datagram session closed: {code} {reason}".TrimEnd());
        }
    }
}
