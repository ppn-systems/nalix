// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using NSubstitute;

namespace Nalix.Tunneling.Tests;

/// <summary>
/// Verifies the one-session-per-connection rule and removal behaviour of <see cref="TunnelSessionRegistry"/>.
/// </summary>
public sealed class TunnelSessionRegistryTests
{
    [Fact]
    public void Register_WhenConnectionAlreadyHasSession_ThrowsInvalidOperationException()
    {
        TunnelSessionRegistry registry = new();
        IConnection consumer = Substitute.For<IConnection>();
        _ = consumer.ConnectionId.Returns(5UL);
        registry.Register(5UL, new TunnelSession(consumer, new TunnelOptions()));

        _ = Assert.Throws<InvalidOperationException>(() =>
            registry.Register(5UL, new TunnelSession(consumer, new TunnelOptions())));
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public void Register_WhenSessionIsNull_ThrowsArgumentNullException()
    {
        TunnelSessionRegistry registry = new();

        _ = Assert.Throws<ArgumentNullException>(() => registry.Register(1UL, null!));
    }

    [Fact]
    public void TryRemove_WhenSessionIsRegistered_ReturnsItAndDecrementsCount()
    {
        TunnelSessionRegistry registry = new();
        TunnelSession session = new(Substitute.For<IConnection>(), new TunnelOptions());
        registry.Register(3UL, session);

        bool removed = registry.TryRemove(3UL, out TunnelSession? found);

        Assert.True(removed);
        Assert.Same(session, found);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public void TryRemove_WhenNoSessionIsRegistered_ReturnsFalse()
    {
        TunnelSessionRegistry registry = new();

        bool removed = registry.TryRemove(99UL, out TunnelSession? found);

        Assert.False(removed);
        Assert.Null(found);
    }

    [Fact]
    public async Task DisposeAsync_WhenSessionWasNeverRegistered_KeepsTheRegisteredSessionForSameConnection()
    {
        TunnelSessionRegistry registry = new();
        IConnection consumer = Substitute.For<IConnection>();
        _ = consumer.ConnectionId.Returns(5UL);
        TunnelSession registered = new(consumer, new TunnelOptions(), registry);
        registry.Register(5UL, registered);
        TunnelSession loser = new(consumer, new TunnelOptions(), registry);

        await loser.DisposeAsync();

        Assert.True(registry.Contains(5UL));
        Assert.True(registry.TryRemove(5UL, out TunnelSession? found));
        Assert.Same(registered, found);
    }

    [Fact]
    public async Task DisposeAsync_WhenSessionIsRegistered_RemovesItsOwnEntry()
    {
        TunnelSessionRegistry registry = new();
        IConnection consumer = Substitute.For<IConnection>();
        _ = consumer.ConnectionId.Returns(6UL);
        TunnelSession session = new(consumer, new TunnelOptions(), registry);
        registry.Register(6UL, session);

        await session.DisposeAsync();

        Assert.False(registry.Contains(6UL));
    }

    [Fact]
    public async Task DisposeAsync_WhenPipeEndsNaturally_DoesNotSelfDeadlockInCleanup()
    {
        using System.Net.Sockets.TcpListener l1 = new(System.Net.IPAddress.Loopback, 0);
        using System.Net.Sockets.TcpListener l2 = new(System.Net.IPAddress.Loopback, 0);
        l1.Start();
        l2.Start();

        using System.Net.Sockets.Socket cClient = new(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        using System.Net.Sockets.Socket pClient = new(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);

        Task<System.Net.Sockets.Socket> a1 = l1.AcceptSocketAsync();
        Task<System.Net.Sockets.Socket> a2 = l2.AcceptSocketAsync();
        await cClient.ConnectAsync(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)l1.LocalEndpoint).Port);
        await pClient.ConnectAsync(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)l2.LocalEndpoint).Port);
        System.Net.Sockets.Socket cServer = await a1;
        System.Net.Sockets.Socket pServer = await a2;

        IConnection consumer = Substitute.For<IConnection>();
        IConnection provider = Substitute.For<IConnection>();
        IConnection.ISocketTransport consumerTransport = Substitute.For<IConnection.ISocketTransport>();
        IConnection.ISocketTransport providerTransport = Substitute.For<IConnection.ISocketTransport>();
        _ = consumer.ConnectionId.Returns(11UL);
        _ = provider.ConnectionId.Returns(22UL);
        _ = consumer.Transport.Returns(consumerTransport);
        _ = provider.Transport.Returns(providerTransport);
        _ = consumerTransport.Unwrap().Returns(cServer);
        _ = providerTransport.Unwrap().Returns(pServer);

        TunnelSession session = new(consumer, new TunnelOptions());
        session.StartTunnel(provider);

        // Close remote endpoints so pipe completes naturally and invokes DisposeAsync() inside finally.
        cClient.Shutdown(System.Net.Sockets.SocketShutdown.Both);
        pClient.Shutdown(System.Net.Sockets.SocketShutdown.Both);

        System.Reflection.FieldInfo pipeTaskField = typeof(TunnelSession).GetField(
            "_pipeTask",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Task? pipeTask = (Task?)pipeTaskField.GetValue(session);
        Assert.NotNull(pipeTask);

        Task completed = await Task.WhenAny(pipeTask!, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(pipeTask, completed);
        await pipeTask!;
    }
}
