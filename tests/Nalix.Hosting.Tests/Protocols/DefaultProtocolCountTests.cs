// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Options;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Connections;
using Nalix.Network.Listeners.Tcp;
using Nalix.Runtime.Dispatching;
using Nalix.Tests.Shared;
using NSubstitute;
using Xunit;
using TransportAsyncCallback = Nalix.Network.Internal.Transport.AsyncCallback;

namespace Nalix.Hosting.Tests.Protocols;

/// <summary>
/// <see cref="DefaultProtocol"/> behind a real TCP listener: what it counts, and that counting leaves both inline
/// paths in place.
/// </summary>
[Collection(TestCollections.RealServer)]
public sealed class DefaultProtocolCountTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    public DefaultProtocolCountTests()
    {
        try
        {
            ObjectPoolManager pool = new(new ObjectPoolOptions { EnableDiagnostics = false });
            ObjectPoolManager.Configure(pool);
            InstanceManager.Instance.Register<IObjectPoolManager>(pool);
            InstanceManager.Instance.Register<ObjectPoolManager>(pool);
        }
        catch (InvalidOperationException)
        {
            // Another test of this assembly configured it already.
        }
    }

    public void Dispose() => InstanceManager.Instance.Clear(dispose: false);

    [Fact]
    public async Task TotalErrors_WhenAFrameDoesNotDecrypt_CountsOne()
    {
        using PacketDispatchChannel dispatch = new(_ => { });
        using DefaultProtocol protocol = new(NullLogger.Instance, dispatch);
        using ConnectionHub hub = new();
        using Listener listener = new((ushort)TestPorts.Next(), protocol, hub);
        using Socket client = await ConnectAsync(listener);
        Connection connection = await AcceptedAsync(hub);

        // Flagged as encrypted before any key was agreed, so it cannot be decrypted.
        byte[] frame = new byte[sizeof(ushort) + 32];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        frame[sizeof(ushort) + (int)PacketHeaderOffset.Flags] = (byte)PacketFlags.ENCRYPTED;
        _ = await client.SendAsync(frame, SocketFlags.None);
        await UntilAsync(() => connection.ErrorCount > 0);

        Assert.Equal(1UL, protocol.TotalErrors);
        Assert.Equal(1UL, protocol.TotalMessages);
    }

    [Fact]
    public async Task ProcessConnection_WithDefaultProtocol_KeepsBothInlinePaths()
    {
        using PacketDispatchChannel dispatch = new(_ => { });
        using DefaultProtocol protocol = new(NullLogger.Instance, dispatch);
        using ConnectionHub hub = new();
        using Listener listener = new((ushort)TestPorts.Next(), protocol, hub);
        using Socket client = await ConnectAsync(listener);
        Connection connection = await AcceptedAsync(hub);

        ConnectionBacking backing = (ConnectionBacking)typeof(Connection)
            .GetField("_backing", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(connection)!;

        Assert.Same(protocol.Statistics, backing.Statistics);
        Assert.True(TransportAsyncCallback.CanRunInline(backing.MessageProcessing));
        Assert.True(TransportAsyncCallback.CanPostProcessInline(backing.MessageProcessed));
    }

    private static async Task<Socket> ConnectAsync(Listener listener)
    {
        listener.Activate();
        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(IPAddress.Loopback, listener.BoundPort).WaitAsync(s_timeout);
        return client;
    }

    private static async Task<Connection> AcceptedAsync(ConnectionHub hub)
    {
        await UntilAsync(() => hub.Count == 1);
        return (Connection)Assert.Single(hub.ListConnections());
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        long deadline = System.Environment.TickCount64 + (long)s_timeout.TotalMilliseconds;
        while (!condition())
        {
            Assert.True(System.Environment.TickCount64 < deadline, "The condition was not met in time.");
            await Task.Delay(5);
        }
    }

    private sealed class Listener(ushort port, IProtocol protocol, IConnectionHub hub)
        : TcpListenerBase(port, protocol, hub, AcceptingGuard())
    {
        public int BoundPort { get; } = port;

        private static IConnectionGuard AcceptingGuard()
        {
            IConnectionGuard guard = Substitute.For<IConnectionGuard>();
            _ = guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);
            return guard;
        }
    }
}
