// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Options;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Datagram;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Connections;

/// <summary>What a connection tells about itself, and what the hub does, while it closes.</summary>
[Collection(TestCollections.NetworkConfig)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class ConnectionClosingTests : IDisposable
{
    private readonly DatagramListener _listener =
        new(0, Substitute.For<IProtocol>(), Substitute.For<IConnectionHub>(), Substitute.For<IDatagramProtectionFactory>());

    public void Dispose() => _listener.Dispose();

    [Theory]
    [InlineData("tcp")]
    [InlineData("websocket")]
    [InlineData("datagram")]
    public void IsClosing_WhileTheCloseHandlersRun_IsTrueBeforeIsDisposed(string transport)
    {
        using ConnectionHub hub = new();
        IConnection connection = this.NewConnection(transport);
        List<(string Where, bool Closing, bool Disposed)> seen = [];
        connection.ConnectionClosed += (_, args) => seen.Add(("closed", args.Connection.IsClosing, args.Connection.IsDisposed));
        hub.ConnectionUnregistered += closing => seen.Add(("unregistered", closing.IsClosing, closing.IsDisposed));
        hub.RegisterConnection(connection);
        bool whileOpen = connection.IsClosing;

        connection.Dispose();

        whileOpen.Should().BeFalse();
        seen.Should().Equal(("closed", true, false), ("unregistered", true, false));
        connection.IsClosing.Should().BeTrue();
        connection.IsDisposed.Should().BeTrue();
    }

    [Theory]
    [InlineData("tcp")]
    [InlineData("websocket")]
    [InlineData("datagram")]
    public void UnregisterConnection_WhenRegistered_ClosesTheConnectionFirstAndRaisesTheEventOnce(string transport)
    {
        using ConnectionHub hub = new();
        IConnection connection = this.NewConnection(transport);
        List<(bool Closing, bool Disposed)> seen = [];
        hub.ConnectionUnregistered += closing => seen.Add((closing.IsClosing, closing.IsDisposed));
        hub.RegisterConnection(connection);

        hub.UnregisterConnection(connection);

        seen.Should().Equal((true, false));
        connection.IsDisposed.Should().BeTrue();
        hub.Count.Should().Be(0);
    }

    [Fact]
    public void UnregisterConnection_WhenNotRegistered_DisposesNothing()
    {
        using ConnectionHub hub = new();
        using IConnection connection = this.NewConnection("tcp");
        int raised = 0;
        hub.ConnectionUnregistered += _ => raised++;

        hub.UnregisterConnection(connection);

        raised.Should().Be(0);
        connection.IsClosing.Should().BeFalse();
        connection.IsDisposed.Should().BeFalse();
    }

    [Fact]
    public void UnregisterConnection_WhenDisposeThrows_ReportsItAndUnregisters()
    {
        using ConnectionHub hub = new();
        IConnection connection = Substitute.For<IConnection>();
        _ = connection.ConnectionId.Returns(0xD15F05EUL);
        connection.When(static c => c.Dispose()).Do(static _ => throw new InvalidOperationException("dispose failed"));
        int raised = 0;
        hub.ConnectionUnregistered += _ => raised++;
        hub.RegisterConnection(connection);
        ConcurrentQueue<string?> reports = [];
        using IDisposable subscription = DiagnosticsEvents.Source.Subscribe(new Observer(reports));

        hub.UnregisterConnection(connection);

        raised.Should().Be(1);
        hub.Count.Should().Be(0);
        reports.Should().Contain(static report => report!.Contains("dispose-error id=000000000D15F05E", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnregisterConnection_WhenAnotherThreadIsClosingIt_UnregistersBeforeItReturns()
    {
        using ConnectionHub hub = new();
        using IConnection connection = this.NewConnection("tcp");
        using ManualResetEventSlim closing = new();
        using ManualResetEventSlim proceed = new();
        int raised = 0;

        // Runs before the handler of the hub, which was added later.
        connection.ConnectionClosed += (_, _) =>
        {
            closing.Set();
            _ = proceed.Wait(TimeSpan.FromSeconds(30));
        };
        hub.ConnectionUnregistered += _ => Interlocked.Increment(ref raised);
        hub.RegisterConnection(connection);
        Task close = Task.Run(connection.Dispose);
        closing.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

        hub.UnregisterConnection(connection);
        int countOnReturn = hub.Count;
        int raisedOnReturn = Volatile.Read(ref raised);
        proceed.Set();
        await close.WaitAsync(TimeSpan.FromSeconds(30));

        countOnReturn.Should().Be(0);
        raisedOnReturn.Should().Be(1);
        raised.Should().Be(1);
    }

    [Theory]
    [InlineData("tcp")]
    [InlineData("websocket")]
    [InlineData("datagram")]
    public async Task ConnectionClosed_WhenManyThreadsAttachAndDetach_RunsEveryHandlerLeftOnce(string transport)
    {
        const int threads = 8;
        const int handlers = 2_000;

        using IConnection connection = this.NewConnection(transport);
        int[][] runs = [.. Enumerable.Range(0, threads).Select(static _ => new int[handlers])];
        using Barrier start = new(threads);

        await Task.WhenAll(Enumerable.Range(0, threads).Select(thread => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            for (int i = 0; i < handlers; i++)
            {
                int index = i;
                EventHandler<IConnectionEventArgs> handler = (_, _) => runs[thread][index]++;
                connection.ConnectionClosed += handler;
                if (i % 16 != 0)
                {
                    connection.ConnectionClosed -= handler;
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))).WaitAsync(TimeSpan.FromMinutes(1));

        connection.Dispose();

        foreach (int[] counts in runs)
        {
            for (int i = 0; i < handlers; i++)
            {
                counts[i].Should().Be(i % 16 == 0 ? 1 : 0);
            }
        }
    }

    private IConnection NewConnection(string transport)
    {
        IPEndPoint endPoint = new(IPAddress.Loopback, 8080);
        IOpCodeExtractor extractor = Substitute.For<IOpCodeExtractor>();
        return transport switch
        {
            "tcp" => new Connection(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp), extractor, endPoint),
            "websocket" => new WebSocketConnection(Substitute.For<WebSocket>(), extractor, endPoint),
            _ => this.NewDatagramConnection(extractor)
        };
    }

    private DatagramConnection NewDatagramConnection(IOpCodeExtractor extractor)
    {
        DatagramIdentity identity = new("u1", PermissionLevel.ESTABLISHED, CipherSuiteType.Chacha20Poly1305, Bytes32.Zero, 1UL);
        return new DatagramConnection(_listener, 99UL, Substitute.For<IDatagramProtection>(), new DatagramEngineOptions(), extractor, in identity);
    }

    private sealed class Observer(ConcurrentQueue<string?> reports) : IObserver<KeyValuePair<string, object?>>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(KeyValuePair<string, object?> value) => reports.Enqueue(value.Value?.ToString());
    }
}
