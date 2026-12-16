// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Identity;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Concurrency;
using Nalix.Network.Connections;
using Nalix.Runtime.Sessions;
using NSubstitute;

using Nalix.Runtime.Extensions;

namespace Nalix.Network.Tests.Connections;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class ConnectionHubTests
{
    private static readonly IOpCodeExtractor s_testOpCodeExtractor = new TestOpCodeExtractor();

    private sealed class TestOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(System.ReadOnlySpan<byte> payload) =>
            payload.Length >= 2 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(payload[0..]) : (ushort)0;
    }

    [Fact]
    public async Task RegisterConnection_WithNewConnection_IncrementsCountAndAllowsLookup()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);

        hub.RegisterConnection(connection);

        hub.Count.Should().Be(1);
        hub.GetConnection(connection.ConnectionId).Should().BeSameAs(connection);
    }

    [Fact]
    public async Task GetConnection_WithSerializedId_ReturnsRegisteredConnection()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);
        hub.RegisterConnection(connection);

        byte[] id = new byte[sizeof(ulong)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(id, connection.ConnectionId);

        hub.GetConnection(id).Should().BeSameAs(connection);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(7)]
    public async Task GetConnection_WithSerializedIdShorterThanEightBytes_ReturnsNull(int length)
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);
        hub.RegisterConnection(connection);

        byte[] id = new byte[sizeof(ulong)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(id, connection.ConnectionId);

        hub.GetConnection(id.AsSpan(0, length)).Should().BeNull();
    }

    [Fact]
    public async Task GetConnection_WithSerializedIdLongerThanEightBytes_ReturnsNull()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);
        hub.RegisterConnection(connection);

        // The first eight bytes are this connection's id, but a 16-byte identifier is not that id.
        byte[] id = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(id, connection.ConnectionId);
        id[8] = 0x5A;

        hub.GetConnection(id).Should().BeNull();
    }

    [Fact]
    public async Task RegisterConnection_WhenAlreadyRegistered_KeepsOwnerHub()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);
        hub.RegisterConnection(connection);

        Action registerAgain = () => hub.RegisterConnection(connection);

        registerAgain.Should().Throw<Nalix.Abstractions.Exceptions.InternalErrorException>();
        hub.GetConnection(connection.ConnectionId).Should().BeSameAs(connection);
        connection.Attributes.TryGetValue(ConnectionAttributes.OwnerHub, out object? owner).Should().BeTrue();
        owner.Should().BeSameAs(hub, "a refused duplicate registration must not detach the connection from its hub");
    }

    [Fact]
    public async Task UnregisterConnection_AfterRegister_DecrementsCountAndRaisesEvent()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);

        IConnection? observed = null;
        hub.ConnectionUnregistered += c => observed = c;

        hub.RegisterConnection(connection);
        hub.UnregisterConnection(connection);

        hub.Count.Should().Be(0);
        observed.Should().NotBeNull();
        observed!.ConnectionId.Should().Be(connection.ConnectionId);
        hub.GetConnection(connection.ConnectionId).Should().BeNull();
    }

    [Fact]
    public async Task ListConnections_ByEndpoint_UsesAddressIndex()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope1 = await ConnectedSocketScope.CreateAsync();
        using ConnectedSocketScope scope2 = await ConnectedSocketScope.CreateAsync();
        using Connection connection1 = new(scope1.ServerSocket, s_testOpCodeExtractor);
        using Connection connection2 = new(scope2.ServerSocket, s_testOpCodeExtractor);

        hub.RegisterConnection(connection1);
        hub.RegisterConnection(connection2);

        hub.ListConnections(connection1.NetworkEndpoint)
           .Should()
           .Contain(connection1)
           .And.Contain(connection2);

        hub.UnregisterConnection(connection1);

        hub.ListConnections(connection1.NetworkEndpoint)
           .Should()
           .NotContain(connection1)
           .And.Contain(connection2);
    }

    [Fact]
    public async Task UnregisterConnection_WhenCalledTwice_RaisesEventOnlyOnce()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);

        int raisedCount = 0;
        hub.ConnectionUnregistered += _ => raisedCount++;

        hub.RegisterConnection(connection);
        hub.UnregisterConnection(connection);
        hub.UnregisterConnection(connection);

        raisedCount.Should().Be(1, "unregistering an already-unregistered connection must be a no-op, not re-raise the event");
        hub.Count.Should().Be(0);
    }

    [Fact]
    public async Task BroadcastWhereAsync_WhenConnectionsCloseAfterSnapshot_SkipsThemAndSendsToTheRest()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope1 = await ConnectedSocketScope.CreateAsync();
        using ConnectedSocketScope scope2 = await ConnectedSocketScope.CreateAsync();
        using ConnectedSocketScope scope3 = await ConnectedSocketScope.CreateAsync();
        using Connection conn1 = new(scope1.ServerSocket, s_testOpCodeExtractor);
        using Connection conn2 = new(scope2.ServerSocket, s_testOpCodeExtractor);
        using Connection conn3 = new(scope3.ServerSocket, s_testOpCodeExtractor);
        Connection[] connections = [conn1, conn2, conn3];
        ConnectedSocketScope[] scopes = [scope1, scope2, scope3];

        foreach (Connection connection in connections)
        {
            hub.RegisterConnection(connection);
        }

        // The first connection the broadcast visits closes every other one: they are still in its snapshot.
        IConnection? first = null;
        bool Predicate(IConnection connection)
        {
            if (first is null)
            {
                first = connection;
                foreach (Connection other in connections)
                {
                    if (!ReferenceEquals(other, connection))
                    {
                        other.Dispose();
                    }
                }
            }

            return true;
        }

        byte[] message = [1, 0, 2, 0, 3, 4, 5, 6];
#pragma warning disable NALIX_NET001
        Func<Task> broadcast = () => hub.BroadcastWhereAsync(message, Predicate);
#pragma warning restore NALIX_NET001

        await broadcast.Should().NotThrowAsync("a connection that closed after the snapshot is skipped, not a broadcast failure");

        ConnectedSocketScope firstScope = scopes[Array.IndexOf(connections, first)];
        byte[] buf = new byte[16];
        int read = await firstScope.ClientSocket.ReceiveAsync(buf).WaitAsync(TimeSpan.FromSeconds(5));
        read.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task MulticastAsync_BufferWhenMemberClosesDuringTransportRead_SendsToTheOtherMembers()
    {
        using ConnectionHub hub = new();

        // Still reports open, but its backing is already gone: it closed between the check and the read.
        IConnection closing = Substitute.For<IConnection>();
        closing.ConnectionId.Returns(1UL);
        closing.Transport.Returns(_ => throw new ObjectDisposedException(nameof(Connection)));

        IConnection.ITransport healthyTransport = Substitute.For<IConnection.ITransport>();
        IConnection healthy = Substitute.For<IConnection>();
        healthy.ConnectionId.Returns(2UL);
        healthy.Transport.Returns(healthyTransport);

        IConnectionGroupRegistry groups = Substitute.For<IConnectionGroupRegistry>();
        groups.GetGroupMembers("room").Returns(new IConnection[] { closing, healthy });

        byte[] message = [1, 0, 2, 0];
#pragma warning disable NALIX_NET001
        Func<Task> multicast = () => hub.MulticastAsync(groups, "room", message);
#pragma warning restore NALIX_NET001

        await multicast.Should().NotThrowAsync("a member that closed while the multicast reached it is skipped");
        _ = healthyTransport.Received(1).SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnregisterConnection_WhenSessionStoreFails_ReclaimsSessionSnapshot()
    {
        ISessionPersistencePolicy testPolicy = NSubstitute.Substitute.For<ISessionPersistencePolicy>();
        testPolicy.ShouldPersist(NSubstitute.Arg.Any<IConnection>()).Returns(true);

        using FailingSessionStore failingStore = new();
        using SessionService sessionService = new(store: failingStore, policy: testPolicy);
        using ConnectionHub hub = new();
        using SessionPersistenceObserver observer = new(hub, sessionService);
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);

        connection.Secret = new Bytes32(RandomNumberGenerator.GetBytes(Bytes32.Size));
        connection.GetRuntimeState().HandshakeEstablished = true;
        connection.Attributes[AttributeKey.FromName("attr-1")] = 1;
        connection.Attributes[AttributeKey.FromName("attr-2")] = 2;
        connection.Attributes[AttributeKey.FromName("attr-3")] = 3;
        connection.Attributes[AttributeKey.FromName("attr-4")] = 4;
        connection.Attributes[AttributeKey.FromName("attr-5")] = 5;

        hub.RegisterConnection(connection);
        hub.UnregisterConnection(connection);

        SessionEntry attempted = await failingStore.WaitForStoreAttemptAsync(TimeSpan.FromSeconds(3));

        // Wait for background persistence to finish throwing and reclaiming
        bool reclaimed = false;
        for (int i = 0; i < 50; i++)
        {
            if (attempted.Snapshot.Secret == Bytes32.Zero)
            {
                reclaimed = true;
                break;
            }
            await Task.Delay(10);
        }

        reclaimed.Should().BeTrue("Session secret should be zeroed after store failure.");
        attempted.Snapshot.Attributes.Should().BeNull();
    }

    [Fact]
    public async Task RegisterConnection_WhenTransportCloseDispatchIsInFlight_DoesNotLeaveClosedConnectionRegistered()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);

        using ManualResetEventSlim handlerEntered = new(false);
        using ManualResetEventSlim releaseHandler = new(false);
        connection.ConnectionClosed += (_, _) =>
        {
            handlerEntered.Set();
            releaseHandler.Wait(TimeSpan.FromSeconds(10));
        };

        connection.OnTransportClosed();
        handlerEntered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

        // The close snapshot of the handler list is already taken: the hub's own handler can no longer fire.
        hub.RegisterConnection(connection);
        releaseHandler.Set();

        SpinWait.SpinUntil(() => connection.IsDisposed, TimeSpan.FromSeconds(10)).Should().BeTrue();
        hub.Count.Should().Be(0, "a connection that finished closing must not stay registered forever");
    }

    private sealed class ConnectedSocketScope : IDisposable
    {
        private ConnectedSocketScope(Socket listenerSocket, Socket clientSocket, Socket serverSocket)
        {
            ListenerSocket = listenerSocket;
            ClientSocket = clientSocket;
            ServerSocket = serverSocket;
        }

        public Socket ListenerSocket { get; }

        public Socket ClientSocket { get; }

        public Socket ServerSocket { get; }

        public static async Task<ConnectedSocketScope> CreateAsync()
        {
            Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);

            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;
            Task<Socket> acceptTask = Task.Run(() => listener.Accept());

            Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(IPAddress.Loopback, port);

            Socket server = await acceptTask;
            return new ConnectedSocketScope(listener, client, server);
        }

        public void Dispose()
        {
            try { ClientSocket.Dispose(); } catch { }
            try { ServerSocket.Dispose(); } catch { }
            try { ListenerSocket.Dispose(); } catch { }
        }
    }

    private static ulong ComposeSnowflakeId(uint sequence)
        => ((ulong)(byte)SnowflakeType.Session << 56)
         | ((ulong)0x12345678u << 24)
         | ((ulong)(sequence & 0x3FFFu) << 10)
         | 1UL;

    private sealed class FailingSessionStore : ISessionStore, IDisposable
    {
        private readonly TaskCompletionSource<SessionEntry> _storeAttempt =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SessionEntry> WaitForStoreAttemptAsync(TimeSpan timeout)
        {
            using CancellationTokenSource cts = new(timeout);
            Task completed = await Task.WhenAny(_storeAttempt.Task, Task.Delay(Timeout.InfiniteTimeSpan, cts.Token));
            if (completed != _storeAttempt.Task)
            {
                throw new TimeoutException("Session store was not invoked in time.");
            }

            return await _storeAttempt.Task;
        }

        public ValueTask StoreAsync(SessionEntry entry, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _storeAttempt.TrySetResult(entry);
            throw new InvalidOperationException("Simulated session-store failure.");
        }

        public ValueTask<SessionScope> ConsumeAsync(ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new SessionScope(null));
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task WriteReportData_WithActiveTraffic_ReportsLiveByteAndPacketCounters()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope = await ConnectedSocketScope.CreateAsync();
        using Connection connection = new(scope.ServerSocket, s_testOpCodeExtractor);

        connection.IncrementBytesSent(512);
        connection.IncrementBytesReceived(256);
        connection.IncrementPacketsDropped();
        hub.RegisterConnection(connection);

        using System.IO.MemoryStream ms = new();
        using (System.Text.Json.Utf8JsonWriter writer = new(ms))
        {
            hub.WriteReportData(writer);
        }

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(ms.ToArray());
        doc.RootElement.GetProperty("TotalConnections").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("TotalBytesSent").GetInt64().Should().Be(512);
        doc.RootElement.GetProperty("TotalBytesReceived").GetInt64().Should().Be(256);
        doc.RootElement.GetProperty("TotalPacketsDropped").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task BroadcastAsync_WhenOneConnectionDisposed_StillBroadcastsToHealthyConnections()
    {
        using ConnectionHub hub = new();
        using ConnectedSocketScope scope1 = await ConnectedSocketScope.CreateAsync();
        using ConnectedSocketScope scope2 = await ConnectedSocketScope.CreateAsync();
        using Connection conn1 = new(scope1.ServerSocket, s_testOpCodeExtractor);
        using Connection conn2 = new(scope2.ServerSocket, s_testOpCodeExtractor);

        hub.RegisterConnection(conn1);
        hub.RegisterConnection(conn2);

        conn1.Dispose();

        byte[] message = [1, 0, 2, 0, 3, 4, 5, 6];
#pragma warning disable NALIX_NET001
        await hub.BroadcastAsync(message);
#pragma warning restore NALIX_NET001

        byte[] buf = new byte[16];
        int read = await scope2.ClientSocket.ReceiveAsync(buf).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(read > 0);
    }
}
