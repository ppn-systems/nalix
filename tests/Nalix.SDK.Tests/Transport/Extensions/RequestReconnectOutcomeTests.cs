// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Tests.TestSupport;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

/// <summary>
/// <see cref="RequestExtensions.TryRequestAsync{TResponse}"/> waits for the auto-reconnect loop when the session is
/// not connected. When that loop ends without a connection (attempts exhausted, or the session disposed while
/// reconnecting) the request must be classified as <see cref="RequestOutcomeKind.NotConnected"/>, not thrown.
/// </summary>
public sealed class RequestReconnectOutcomeTests : IDisposable
{
    public RequestReconnectOutcomeTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task TryRequestAsync_WhenReconnectGivesUp_ReturnsNotConnected()
    {
        using GatedReconnectSession session = new(() => new NetworkException("connect refused"));

        RequestOutcome<TimeSync> outcome = await RequestWhileReconnectingAsync(session);

        Assert.Equal(RequestOutcomeKind.NotConnected, outcome.Kind);
        Assert.IsType<NetworkException>(outcome.Error);
        Assert.IsType<TimeoutException>(outcome.Error!.InnerException);
    }

    [Fact]
    public async Task TryRequestAsync_WhenSessionDisposedDuringReconnect_ReturnsNotConnected()
    {
        using GatedReconnectSession session = new(() => new ObjectDisposedException(nameof(GatedReconnectSession)));

        RequestOutcome<TimeSync> outcome = await RequestWhileReconnectingAsync(session);

        Assert.Equal(RequestOutcomeKind.NotConnected, outcome.Kind);
        Assert.IsType<NetworkException>(outcome.Error);
        Assert.IsType<ObjectDisposedException>(outcome.Error!.InnerException);
    }

    [Fact]
    public async Task TryRequestAsync_WhenAutoReconnectIsOnButNothingIsReconnecting_ReturnsNotConnected()
    {
        // Auto-reconnect is enabled, but the session was never connected, so no reconnect is in flight to wait for.
        using TcpSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = 1,
            AutoReconnectEnabled = true,
        });
        Assert.False(session.IsConnected);
        Assert.False(session.ReconnectSupervisor.IsReconnecting);

        TimeSync ping = new();
        ping.Initialize(ControlType.PING, 1234, PacketFlags.NONE);

        RequestOutcome<TimeSync> outcome = await session.TryRequestAsync<TimeSync>(
            ping,
            options: RequestOptions.Default.WithTimeout(2_000),
            ct: TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(RequestOutcomeKind.NotConnected, outcome.Kind);
        Assert.IsType<NetworkException>(outcome.Error);
    }

    [Fact]
    public async Task AwaitReadyOrThrowAsync_WhenCallerCancelsDuringReconnect_ThrowsOperationCanceled()
    {
        using GatedReconnectSession session = new(() => new NetworkException("connect refused"));
        session.RaiseDrop();
        Assert.True(session.ReconnectSupervisor.IsReconnecting);
        await session.ConnectEntered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        using CancellationTokenSource caller = new();
        ValueTask wait = RequestExtensions.AwaitReadyOrThrowAsync(session, 30_000, nameof(TimeSync), caller.Token);
        caller.Cancel();

        // The caller's own cancellation is not a connection failure: it must not be wrapped in NetworkException.
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => wait.AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        session.OpenGate();
    }

    [Fact]
    public async Task StreamAsync_WhileReconnecting_StopsWaitingAtTheDeadline()
    {
        using GatedReconnectSession session = new(() => new NetworkException("connect refused"));
        session.RaiseDrop();
        Assert.True(session.ReconnectSupervisor.IsReconnecting);
        await session.ConnectEntered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        TimeSync ping = new();
        ping.Initialize(ControlType.PING, 1234, PacketFlags.NONE);

        // No per-attempt timeout, only an overall deadline. DeadlineMs covers waiting for a reconnect,
        // so the stream must stop waiting for the (never finishing) reconnect once the deadline is spent.
        RequestOptions options = RequestOptions.Default.WithTimeout(0).WithDeadline(200);
        IAsyncEnumerator<GatedStreamItem> stream = session
            .StreamAsync<GatedStreamItem>(ping, options, TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(TestContext.Current.CancellationToken);

        try
        {
            Task<bool> next = stream.MoveNextAsync().AsTask();
            _ = await Assert.ThrowsAsync<NetworkException>(
                () => next.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        }
        finally
        {
            session.OpenGate();
            await stream.DisposeAsync();
        }
    }

    public void Dispose() => Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);

    private static async Task<RequestOutcome<TimeSync>> RequestWhileReconnectingAsync(GatedReconnectSession session)
    {
        // The drop starts the reconnect loop, whose only attempt blocks in ConnectAsync until the gate opens,
        // so the request below is guaranteed to be waiting on the in-flight reconnect.
        session.RaiseDrop();
        Assert.True(session.ReconnectSupervisor.IsReconnecting);

        TimeSync ping = new();
        ping.Initialize(ControlType.PING, 1234, PacketFlags.NONE);

        ValueTask<RequestOutcome<TimeSync>> request = session.TryRequestAsync<TimeSync>(
            ping,
            options: RequestOptions.Default.WithTimeout(30_000),
            ct: TestContext.Current.CancellationToken);

        await session.ConnectEntered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        session.OpenGate();

        return await request.AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// A session that is never connected; its reconnect attempt waits on a gate and then fails with the given error.
    /// </summary>
    private sealed class GatedReconnectSession(Func<Exception> connectError) : TransportSession
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _connectEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private EventHandler<Exception>? _onDisconnected;

        public override TransportOptions Options { get; } = new()
        {
            AutoReconnectEnabled = true,
            ReconnectMaxAttempts = 1,
            ReconnectBaseDelayMillis = 1,
            ReconnectMaxDelayMillis = 1,
        };

        public Task ConnectEntered => _connectEntered.Task;

        public override bool IsConnected => false;

        public override event EventHandler? OnConnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnDisconnected
        {
            add => _onDisconnected += value;
            remove => _onDisconnected -= value;
        }

        public override event EventHandler<IBufferLease>? OnMessageReceived
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnError
        {
            add { }
            remove { }
        }

        public void RaiseDrop() => _onDisconnected?.Invoke(this, new NetworkException("drop"));

        public void OpenGate() => _gate.TrySetResult();

        public override async Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
        {
            _ = _connectEntered.TrySetResult();
            await _gate.Task.WaitAsync(ct).ConfigureAwait(false);
            throw connectError();
        }

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
            => Task.FromException(new NetworkException("not connected"));

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => Task.FromException(new NetworkException("not connected"));

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }
}
