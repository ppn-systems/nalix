// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Buffers;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Xunit;

namespace Nalix.Network.Tests.Connections;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class WebSocketConnectionReliabilityTests
{
    private static readonly byte[] Payload = [1, 2, 3, 4];

    [Fact]
    public async Task SendAsync_WhenPendingSendsExceedsMax_ThrowsNetworkException()
    {
        EnsureRegistered();
        NetworkWebSocketOptions options = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;
        options.MaxPendingSends = 1;
        options.SendTimeoutMs = 5_000;

        try
        {
            using BlockedSendWebSocket socket = new();
            using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));

            Task first = connection.Transport.SendAsync(Payload).AsTask();
            await socket.WaitForSendStartedAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Func<Task> second = () => connection.Transport.SendAsync(Payload).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            _ = await second.Should().ThrowAsync<NetworkException>(
                "WebSocketConnection must reject concurrent sends exceeding MaxPendingSends");

            socket.UnblockSend();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task SendAsync_WhenSendExceedsTimeoutMs_ThrowsTimeoutException()
    {
        EnsureRegistered();
        NetworkWebSocketOptions options = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;
        options.MaxPendingSends = 1024;
        options.SendTimeoutMs = 80;

        try
        {
            using BlockedSendWebSocket socket = new();
            using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));

            Func<Task> act = () => connection.Transport.SendAsync(Payload).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            var ex = await act.Should().ThrowAsync<TimeoutException>(
                "WebSocketConnection must time out stuck SendAsync operations past SendTimeoutMs");
            ex.Which.Message.Should().Contain("WebSocket send");

            socket.UnblockSend();
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task ReceiveLoop_WhenTextFrameArrives_ClosesWithInvalidMessageTypeAndSkipsDispatch()
    {
        EnsureRegistered();

        using TextFrameWebSocket socket = new();
        using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));

        int dispatched = 0;
        connection.MessageProcessing += (_, _) => Interlocked.Increment(ref dispatched);

        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionClosed += (_, _) => _ = closed.TrySetResult();

        connection.Transport.BeginReceive();

        WebSocketCloseStatus? status = await socket.CloseStatusTask.WaitAsync(TimeSpan.FromSeconds(5));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        status.Should().Be(WebSocketCloseStatus.InvalidMessageType, "WebSocket text frames must be rejected with 1003 InvalidMessageType");
        dispatched.Should().Be(0, "rejected text frames must never enter MessageProcessing");
    }

    [Fact]
    public async Task ReceiveLoop_WhenNonFatalExceptionThrown_EmitsWarningDiagnosticEvent()
    {
        EnsureRegistered();

        ConcurrentQueue<KeyValuePair<string, object?>> events = new();
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new Observer(events));

        using FaultingReceiveWebSocket socket = new();
        using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));

        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionClosed += (_, _) => _ = closed.TrySetResult();

        connection.Transport.BeginReceive();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        events.Should().Contain(
            e => e.Key == DiagnosticsEvents.Internal.Warning,
            "non-fatal exceptions in RECEIVE_LOOP_ASYNC must emit diagnostics instead of being swallowed by if (false)");
    }

    private static void EnsureRegistered()
    {
        InstanceManager.Instance.Register<ILogger>(NullLogger.Instance);
        _ = ConfigurationManager.Instance.Get<Nalix.Framework.Options.ObjectPoolOptions>();
        _ = InstanceManager.Instance.GetOrCreateInstance<BufferPoolManager>();
        InstanceManager.Instance.Register<Nalix.Abstractions.IObjectPoolManager>(ObjectPoolManager.Shared);
        InstanceManager.Instance.Register<ObjectPoolManager>(ObjectPoolManager.Shared);
    }

    private sealed class StubOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    private sealed class Observer(ConcurrentQueue<KeyValuePair<string, object?>> events) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(KeyValuePair<string, object?> value) => events.Enqueue(value);
    }

    private sealed class BlockedSendWebSocket : WebSocket
    {
        private readonly TaskCompletionSource _sendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseSend = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state = (int)WebSocketState.Open;

        public Task WaitForSendStartedAsync() => _sendStarted.Task;
        public void UnblockSend() => _ = _releaseSend.TrySetResult();

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);
        public override string? SubProtocol => null;
        public override void Abort() { Volatile.Write(ref _state, (int)WebSocketState.Aborted); _ = _releaseSend.TrySetCanceled(); }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => new TaskCompletionSource<WebSocketReceiveResult>().Task.WaitAsync(cancellationToken);
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            _ = _sendStarted.TrySetResult();
            return _releaseSend.Task.WaitAsync(cancellationToken);
        }
        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            _ = _sendStarted.TrySetResult();
            return new ValueTask(_releaseSend.Task.WaitAsync(cancellationToken));
        }
    }

    private sealed class TextFrameWebSocket : WebSocket
    {
        private readonly TaskCompletionSource<WebSocketCloseStatus?> _closeStatus = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state = (int)WebSocketState.Open;
        private int _receiveCalls;

        public Task<WebSocketCloseStatus?> CloseStatusTask => _closeStatus.Task;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);
        public override string? SubProtocol => null;

        public override void Abort()
        {
            Volatile.Write(ref _state, (int)WebSocketState.Aborted);
            _ = _closeStatus.TrySetResult(null);
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => this.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            Volatile.Write(ref _state, (int)WebSocketState.CloseSent);
            _ = _closeStatus.TrySetResult(closeStatus);
            return Task.CompletedTask;
        }

        public override void Dispose() { }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _receiveCalls) == 1)
            {
                byte[] text = "hello"u8.ToArray();
                text.CopyTo(buffer.Array!, buffer.Offset);
                return Task.FromResult(new WebSocketReceiveResult(text.Length, WebSocketMessageType.Text, endOfMessage: true));
            }

            Volatile.Write(ref _state, (int)WebSocketState.Closed);
            return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true, WebSocketCloseStatus.NormalClosure, "done"));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class FaultingReceiveWebSocket : WebSocket
    {
        private int _state = (int)WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);
        public override string? SubProtocol => null;
        public override void Abort() => Volatile.Write(ref _state, (int)WebSocketState.Aborted);
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.FromException<WebSocketReceiveResult>(new InvalidOperationException("Simulated non-fatal receive fault"));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
