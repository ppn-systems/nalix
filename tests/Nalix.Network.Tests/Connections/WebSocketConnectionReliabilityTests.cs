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
            FluentAssertions.Specialized.ExceptionAssertions<TimeoutException> ex = await act.Should().ThrowAsync<TimeoutException>(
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

    [Fact]
    public async Task SendAsync_WithZeroTimeoutAndLinkedCts_CoversFastContendedTimeoutAndCancellationPaths()
    {
        EnsureRegistered();
        NetworkWebSocketOptions options = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        int originalMax = options.MaxPendingSends;
        int originalTimeout = options.SendTimeoutMs;

        try
        {
            // 1. SendTimeoutMs = 0: sync completion, async completion, and contended lock acquisition
            options.MaxPendingSends = 1024;
            options.SendTimeoutMs = 0;

            using ImmediateSendWebSocket fastWs = new();
            using WebSocketConnection fastConn = new(fastWs, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));
            await fastConn.Transport.SendAsync(Payload);

            using BlockedSendWebSocket asyncWs = new();
            using WebSocketConnection asyncConn = new(asyncWs, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));
            Task asyncSend = asyncConn.Transport.SendAsync(Payload).AsTask();
            await asyncWs.WaitForSendStartedAsync().WaitAsync(TimeSpan.FromSeconds(5));
            asyncWs.UnblockSend();
            await asyncSend.WaitAsync(TimeSpan.FromSeconds(5));

            IAsyncDisposable heldLock = await fastConn.Transport.AcquireSendLockAsync();
            Task queued = fastConn.Transport.SendAsync(Payload).AsTask();
            await Task.Delay(30);
            await heldLock.DisposeAsync();
            await queued.WaitAsync(TimeSpan.FromSeconds(5));

            // 2. SendTimeoutMs > 0 waiting on held SendLock -> TimeoutException
            options.SendTimeoutMs = 80;
            using ImmediateSendWebSocket lockTimeoutWs = new();
            using WebSocketConnection lockTimeoutConn = new(lockTimeoutWs, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));
            IAsyncDisposable heldLock2 = await lockTimeoutConn.Transport.AcquireSendLockAsync();
            try
            {
                Func<Task> lockWaitTimeout = () => lockTimeoutConn.Transport.SendAsync(Payload).AsTask();
                FluentAssertions.Specialized.ExceptionAssertions<TimeoutException> lockEx = await lockWaitTimeout.Should().ThrowAsync<TimeoutException>();
                lockEx.Which.Message.Should().Contain("WebSocket send lock");
            }
            finally
            {
                await heldLock2.DisposeAsync();
            }

            // 3. SendTimeoutMs > 0 with uncancelable reuse & cancelable linked CTS
            options.SendTimeoutMs = 5_000;
            await lockTimeoutConn.Transport.SendAsync(Payload);
            await lockTimeoutConn.Transport.SendAsync(Payload);

            using CancellationTokenSource ctsOk = new();
            await lockTimeoutConn.Transport.SendAsync(Payload, ctsOk.Token);

            using BlockedSendWebSocket blockedWs = new();
            using WebSocketConnection cancelConn = new(blockedWs, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));
            using CancellationTokenSource ctsCancel = new(40);
            Func<Task> callerCanceled = () => cancelConn.Transport.SendAsync(Payload, ctsCancel.Token).AsTask();
            _ = await callerCanceled.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            options.MaxPendingSends = originalMax;
            options.SendTimeoutMs = originalTimeout;
        }
    }

    [Fact]
    public async Task ReceiveLoop_WhenFragmentedTextMessageArrives_ClosesWithInvalidMessageType()
    {
        EnsureRegistered();

        using FragmentedTextWebSocket socket = new();
        using WebSocketConnection connection = new(socket, new StubOpCodeExtractor(), new IPEndPoint(IPAddress.Loopback, 0));

        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.ConnectionClosed += (_, _) => _ = closed.TrySetResult();

        connection.Transport.BeginReceive();

        WebSocketCloseStatus? status = await socket.CloseStatusTask.WaitAsync(TimeSpan.FromSeconds(5));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        status.Should().Be(WebSocketCloseStatus.InvalidMessageType);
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

    private sealed class ImmediateSendWebSocket : WebSocket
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
            => new TaskCompletionSource<WebSocketReceiveResult>().Task.WaitAsync(cancellationToken);
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private sealed class FragmentedTextWebSocket : WebSocket
    {
        private readonly TaskCompletionSource<WebSocketCloseStatus?> _closeStatus = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state = (int)WebSocketState.Open;
        private int _calls;

        public Task<WebSocketCloseStatus?> CloseStatusTask => _closeStatus.Task;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => (WebSocketState)Volatile.Read(ref _state);
        public override string? SubProtocol => null;
        public override void Abort() { Volatile.Write(ref _state, (int)WebSocketState.Aborted); _ = _closeStatus.TrySetResult(null); }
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
            int n = Interlocked.Increment(ref _calls);
            if (n == 1)
            {
                // Non-empty non-final binary frame followed by a text continuation triggers HANDLE_LARGE_MESSAGE_ASYNC.
                buffer.Array![buffer.Offset] = 0x01;
                return Task.FromResult(new WebSocketReceiveResult(1, WebSocketMessageType.Binary, endOfMessage: false));
            }
            if (n == 2)
            {
                buffer.Array![buffer.Offset] = (byte)'a';
                return Task.FromResult(new WebSocketReceiveResult(1, WebSocketMessageType.Text, endOfMessage: true));
            }

            Volatile.Write(ref _state, (int)WebSocketState.Closed);
            return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true, WebSocketCloseStatus.NormalClosure, "done"));
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
