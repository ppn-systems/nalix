// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Connections;

/// <summary>The limit for pending sends, as the two stream connections apply it to callers of the send lock.</summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionSendGateLimitTests : IDisposable
{
    private const int Limit = 3;

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);

    private readonly ConfigurationOptionsScope<NetworkSocketOptions> _tcpOptions = new();
    private readonly ConfigurationOptionsScope<NetworkWebSocketOptions> _webSocketOptions = new();
    private readonly LoopbackPairs _pairs = new();
    private readonly Socket _accept = WebSocketPair.Listen();
    private readonly List<WebSocketPair> _webSockets = [];

    public ConnectionSendGateLimitTests()
    {
        _tcpOptions.Options.MaxPendingSends = Limit;
        _webSocketOptions.Options.MaxPendingSends = Limit;
    }

    public void Dispose()
    {
        foreach (WebSocketPair pair in _webSockets)
        {
            pair.Dispose();
        }

        _accept.Dispose();
        _pairs.Dispose();
        _tcpOptions.Dispose();
        _webSocketOptions.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireSendLockAsync_WhenMoreCallersWaitThanTheLimit_ClosesTheConnectionOnce(bool webSocket)
    {
        IConnection connection = this.Connect(webSocket);
        IConnection.ITransport transport = connection.Transport;
        int closed = 0;
        connection.ConnectionClosed += (_, _) => Interlocked.Increment(ref closed);
        using WarningLog warnings = new(connection);
        IAsyncDisposable held = await transport.AcquireSendLockAsync();
        List<Task> waiting = [.. Enumerable.Range(0, Limit).Select(_ => TakeAsync(transport))];
        bool closedAtTheLimit = connection.IsDisposed;

        waiting.Add(TakeAsync(transport));
        waiting.Add(TakeAsync(transport));

        closedAtTheLimit.Should().BeFalse();
        connection.IsDisposed.Should().BeTrue();
        closed.Should().Be(1);
        warnings.Messages.Should().ContainSingle().Which.Should().Contain($"MaxPendingSends={Limit}");
        await held.DisposeAsync();
        await Task.WhenAll(waiting).WaitAsync(s_deadline);
        await TakeAsync(transport).WaitAsync(s_deadline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireSendLockAsync_WhenTheLimitIsZero_KeepsTheConnectionOpen(bool webSocket)
    {
        _tcpOptions.Options.MaxPendingSends = 0;
        _webSocketOptions.Options.MaxPendingSends = 0;
        IConnection connection = this.Connect(webSocket);
        IConnection.ITransport transport = connection.Transport;
        IAsyncDisposable held = await transport.AcquireSendLockAsync();

        List<Task> waiting = [.. Enumerable.Range(0, 5_000).Select(_ => TakeAsync(transport))];

        connection.IsDisposed.Should().BeFalse();
        await held.DisposeAsync();
        await Task.WhenAll(waiting).WaitAsync(s_deadline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireSendLockAsync_WhenAWaitingCallerIsCancelled_GivesItsPlaceBack(bool webSocket)
    {
        IConnection connection = this.Connect(webSocket);
        IConnection.ITransport transport = connection.Transport;
        using CancellationTokenSource cancellation = new();
        IAsyncDisposable held = await transport.AcquireSendLockAsync();
        List<Task> waiting = [.. Enumerable.Range(0, Limit - 1).Select(_ => TakeAsync(transport))];
        Task cancelled = TakeAsync(transport, cancellation.Token);
        await cancellation.CancelAsync();
        Func<Task> awaitCancelled = () => cancelled.WaitAsync(s_deadline);
        await awaitCancelled.Should().ThrowAsync<OperationCanceledException>();

        waiting.Add(TakeAsync(transport));

        connection.IsDisposed.Should().BeFalse();
        await held.DisposeAsync();
        await Task.WhenAll(waiting).WaitAsync(s_deadline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcquireSendLockAsync_WithACancelledTokenAtAFullCount_ClosesNothing(bool webSocket)
    {
        IConnection connection = this.Connect(webSocket);
        IConnection.ITransport transport = connection.Transport;
        IAsyncDisposable held = await transport.AcquireSendLockAsync();
        List<Task> waiting = [.. Enumerable.Range(0, Limit).Select(_ => TakeAsync(transport))];

        Func<Task> act = () => TakeAsync(transport, new CancellationToken(canceled: true)).WaitAsync(s_deadline);

        await act.Should().ThrowAsync<OperationCanceledException>();
        connection.IsDisposed.Should().BeFalse();
        await held.DisposeAsync();
        await Task.WhenAll(waiting).WaitAsync(s_deadline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendAsync_WhenWaitingCallersFillTheLimit_IsRefusedAndKeepsTheConnectionOpen(bool webSocket)
    {
        IConnection connection = this.Connect(webSocket);
        IConnection.ITransport transport = connection.Transport;
        IAsyncDisposable held = await transport.AcquireSendLockAsync();
        List<Task> waiting = [.. Enumerable.Range(0, Limit).Select(_ => TakeAsync(transport))];

        Func<Task> act = () => transport.SendAsync(new byte[] { 1 }).AsTask().WaitAsync(s_deadline);

        await act.Should().ThrowAsync<NetworkException>();
        connection.IsDisposed.Should().BeFalse();
        await held.DisposeAsync();
        await Task.WhenAll(waiting).WaitAsync(s_deadline);
    }

    /// <summary>Takes the send lock and gives it back. The caller counts as waiting once this call has returned.</summary>
    private static async Task TakeAsync(IConnection.ITransport transport, CancellationToken cancellationToken = default)
    {
        await using IAsyncDisposable scope = await transport.AcquireSendLockAsync(cancellationToken);
    }

    private IConnection Connect(bool webSocket)
    {
        if (!webSocket)
        {
            return _pairs.Connect(new NoOpCodeExtractor());
        }

        WebSocketPair pair = WebSocketPair.Create(_accept);
        _webSockets.Add(pair);
        return pair.Connection;
    }

    private sealed class NoOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    /// <summary>The Warning entries of the gate about one connection.</summary>
    private sealed class WarningLog : IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _id;
        private readonly IDisposable _subscription;

        public WarningLog(IConnection connection)
        {
            _id = $"id={connection.ConnectionId:X16}";
            _subscription = DiagnosticsEvents.Source.Subscribe(this);
        }

        public ConcurrentQueue<string> Messages { get; } = new();

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog { Tag: "NW.ConnectionSendGate:AcquireScopeAsync" } log && log.Message.Contains(_id, StringComparison.Ordinal))
            {
                this.Messages.Enqueue(log.Message);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose() => _subscription.Dispose();
    }
}
