// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Time;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Time;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Connections;

/// <summary>
/// The time a client has for its handshake starts when the server begins to read from it, not while the connection
/// waits in the accept queue.
/// </summary>
public sealed class ConnectionHandshakeDeadlineTests : IDisposable
{
    private readonly LoopbackPairs _pairs = new();
    private readonly CountingProtocol _protocol = new();

    public void Dispose()
    {
        _pairs.Dispose();
        _protocol.Dispose();
    }

    [Fact]
    public void BeginReceive_WhenCalledOnTcpConnection_StartsTheDeadlineOnce()
    {
        Connection connection = _pairs.Connect(_protocol);

        AssertDeadlineStartsWithBeginReceive(connection);
    }

    [Fact]
    public void BeginReceive_WhenCalledOnWebSocketConnection_StartsTheDeadlineOnce()
    {
        using Socket accept = WebSocketPair.Listen();
        using WebSocketPair pair = WebSocketPair.Create(accept);

        AssertDeadlineStartsWithBeginReceive(pair.Connection);
    }

    [Fact]
    public void OnAccept_WhenTheConnectionClosedInTheQueue_ReportsHowLongItWaited()
    {
        using Socket accept = WebSocketPair.Listen();
        using WebSocketPair pair = WebSocketPair.Create(accept);
        pair.Connection.Dispose();
        using LogCapture capture = new($"connection-id={pair.Connection.ConnectionId} ");

        _protocol.OnAccept(pair.Connection, CancellationToken.None);

        string message = Assert.Single(capture.Messages);
        Assert.StartsWith("closed-before-accept ", message, StringComparison.Ordinal);
        Assert.Contains(" waited-ms=", message, StringComparison.Ordinal);
    }

    private static void AssertDeadlineStartsWithBeginReceive(IConnection connection)
    {
        TimingWheel.ITimeoutTrackedConnection tracked = (TimingWheel.ITimeoutTrackedConnection)connection;
        Assert.Equal(0, tracked.ReceivingSinceMs);

        connection.Transport.BeginReceive(CancellationToken.None);
        long startedAt = tracked.ReceivingSinceMs;
        Assert.NotEqual(0, startedAt);

        Assert.True(SpinWait.SpinUntil(() => Clock.UnixMillisecondsNow() > startedAt, TimeSpan.FromSeconds(5)));
        connection.Transport.BeginReceive(CancellationToken.None);
        Assert.Equal(startedAt, tracked.ReceivingSinceMs);
    }

    /// <summary>Collects the entries about one connection; the listener is process-wide.</summary>
    private sealed class LogCapture : IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _marker;
        private readonly IDisposable _subscription;

        public LogCapture(string marker)
        {
            _marker = marker;
            _subscription = DiagnosticsEvents.Source.Subscribe(this);
        }

        public List<string> Messages { get; } = [];

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog { Tag: "NW.Protocol:OnAccept" } log && log.Message.Contains(_marker, StringComparison.Ordinal))
            {
                this.Messages.Add(log.Message);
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
