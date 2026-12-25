// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Transport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

/// <summary>
/// Regression: an admitted async send that finished while its connection's <c>Dispose</c> was still running released the
/// last count on the pooled socket instance. The instance was returned to the pool mid-dispose, and the rest of
/// <c>Dispose</c> then disposed the socket of whichever connection re-rented it.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class SocketConnectionDisposeTests : IDisposable
{
    private readonly List<IDisposable> _resources = [];

    public void Dispose()
    {
        SocketConnection.s_afterShutdownHook = null;
        SocketConnection.s_afterSyncWriteFailedHook = null;

        foreach (IDisposable resource in _resources)
        {
            try { resource.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    [Fact]
    public async Task Dispose_WhenAdmittedSendFinishesDuringDispose_DoesNotReturnInstanceBeforeDisposeEnds()
    {
        (Socket server, Socket client) = CreatePair();
        server.SendBufferSize = 4096;
        client.ReceiveBufferSize = 4096;

        Connection connection = new(server, new DummyOpCodeExtractor());
        _resources.Add(connection);

        // The peer never reads, so an admitted async send stays pending until the socket is shut down.
        byte[] payload = new byte[60_000];
        Task pending = null!;
        for (int i = 0; i < 10_000 && pending is null; i++)
        {
            ValueTask vt = connection.Transport.SendAsync(payload);
            if (!vt.IsCompleted)
            {
                pending = vt.AsTask();
            }
        }

        pending.Should().NotBeNull("an async send must still be in flight for the test to exercise the race");

        SocketConnection? instance = null;
        int generationDuringDispose = 0;
        bool pendingCompletedBeforeDisposeContinued = false;
        int generationAfterPendingFinished = 0;

        SocketConnection.s_afterShutdownHook = socket =>
        {
            instance = socket;
            generationDuringDispose = socket.Generation;

            // Shutdown has released the pending send. Wait for it to finish while DISPOSE is still on the stack.
            try { _ = pending.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }

            pendingCompletedBeforeDisposeContinued = pending.IsCompleted;
            generationAfterPendingFinished = socket.Generation;
        };

        connection.Dispose();

        pendingCompletedBeforeDisposeContinued.Should().BeTrue("the pending send must have finished while DISPOSE was paused");
        generationAfterPendingFinished.Should().Be(generationDuringDispose,
            "the instance must not be returned to the pool while its own DISPOSE is still running");
        instance.Should().NotBeNull();
        instance!.Generation.Should().Be(generationDuringDispose + 1,
            "once DISPOSE finishes, the instance must be returned to the pool, once");
        ReadFlag(instance, "_users").Should().Be(0);
    }

    [Fact]
    public void Dispose_WhenCalledAgainWhileTheFirstStillRuns_ChangesNothing()
    {
        (Socket server, Socket _) = CreatePair();

        Mock<IConnection> owner = new();
        _ = owner.Setup(o => o.NetworkEndpoint).Returns(new Mock<INetworkEndpoint>().Object);

        SocketConnection instance = new();
        instance.Initialize(server, owner.Object);
        int generation = instance.Generation;

        (int Generation, int Users) before = default;
        (int Generation, int Users) after = default;
        SocketConnection.s_afterShutdownHook = socket =>
        {
            if (!ReferenceEquals(socket, instance))
            {
                return;
            }

            before = (socket.Generation, ReadFlag(socket, "_users"));
            socket.Dispose();
            after = (socket.Generation, ReadFlag(socket, "_users"));
        };

        instance.Dispose();

        before.Generation.Should().Be(generation);
        after.Should().Be(before, "a second close takes no count and returns nothing");
        instance.Generation.Should().Be(generation + 1);
        ReadFlag(instance, "_users").Should().Be(0);
    }

    [Fact]
    public void Send_WhenDisposedAfterFailedWriteReleasesLock_DoesNotReturnInstanceBeforeSendEnds()
    {
        (Socket server, Socket _) = CreatePair();

        // A write on a socket shut down for sending fails, so the send takes its close path.
        server.Shutdown(SocketShutdown.Send);

        Mock<IConnection> owner = new();
        _ = owner.Setup(o => o.NetworkEndpoint).Returns(new Mock<INetworkEndpoint>().Object);

        SocketConnection instance = new();
        instance.Initialize(server, owner.Object);
        int generation = instance.Generation;

        int generationAfterDispose = 0;
        SocketConnection.s_afterSyncWriteFailedHook = socket =>
        {
            if (!ReferenceEquals(socket, instance))
            {
                return;
            }

            // Another thread closes the connection once the failed write has released the write lock.
            socket.Dispose();
            generationAfterDispose = socket.Generation;
        };

        SocketConnection.SendResult result = instance.Send(new byte[] { 1, 2, 3 }, generation);

        result.Should().Be(SocketConnection.SendResult.Aborted);
        generationAfterDispose.Should().Be(generation,
            "the instance must not be returned to the pool while the failed send is still closing its session");
        instance.Generation.Should().NotBe(generation, "once the send ends, the disposed instance must be returned to the pool");
        ReadFlag(instance, "_closeSignaled").Should().Be(0, "the next connection that rents the instance must still get its close callback");
        ReadFlag(instance, "_cancelSignaled").Should().Be(0, "the next connection that rents the instance must still receive");
    }

    [Fact]
    public async Task Dispose_AfterUnwrapWithPendingReceive_KeepsReceiveBufferUntilReceiveEnds()
    {
        (Socket server, Socket client) = CreatePair();

        Mock<IConnection> owner = new();
        _ = owner.Setup(o => o.NetworkEndpoint).Returns(new Mock<INetworkEndpoint>().Object);

        SocketConnection instance = new();
        instance.Initialize(server, owner.Object);

        // No data has arrived, so the loop leaves a receive posted on the socket.
        instance.BeginReceive();
        Task receiveLoop = instance.ReceiveLoopTask!;
        receiveLoop.IsCompleted.Should().BeFalse();

        // The detached socket stays open, so nothing aborts that receive.
        Socket detached = instance.Unwrap();
        int generation = instance.Generation;
        byte[] receiveBuffer = (byte[])typeof(SocketConnection)
            .GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

        Stopwatch elapsed = Stopwatch.StartNew();
        instance.Dispose();
        elapsed.Stop();

        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2), "Dispose must not wait for a receive that only the new owner's peer can end");
        typeof(SocketConnection).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)
            .Should().BeSameAs(receiveBuffer, "the kernel may still write into the buffer of the posted receive, so it must not go back to the pool");
        instance.Generation.Should().Be(generation, "the instance must stay out of the pool while its receive is still posted");

        // The peer's bytes end the posted receive; only then may the instance be released.
        _ = client.Send(new byte[] { 1, 2, 3, 4 });
        await receiveLoop.WaitAsync(TimeSpan.FromSeconds(10));

        SpinWait.SpinUntil(() => instance.Generation != generation, TimeSpan.FromSeconds(10))
            .Should().BeTrue("once the receive loop ends, the disposed instance must be returned to the pool");
        detached.Connected.Should().BeTrue("disposing the connection must not close the detached socket");
    }

    private static int ReadFlag(SocketConnection instance, string name)
        => (int)typeof(SocketConnection).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private (Socket Server, Socket Client) CreatePair()
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(listener);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(client);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);

        Socket server = listener.Accept();
        _resources.Add(server);
        return (server, client);
    }

    private sealed class DummyOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }
}
