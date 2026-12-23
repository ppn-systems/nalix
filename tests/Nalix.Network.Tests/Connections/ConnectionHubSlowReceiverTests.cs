// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Environment.Configuration;
using Nalix.Network.Connections;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Options;
using Xunit;

namespace Nalix.Network.Tests.Connections;

/// <summary>One receiver that stops reading must not hold up a packet broadcast to the others.</summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.NetworkConfig)]
public sealed class ConnectionHubSlowReceiverTests : IDisposable
{
    private const int PacketCount = 400;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly List<IDisposable> _resources = [];

    public void Dispose()
    {
        foreach (IDisposable resource in _resources)
        {
            try { resource.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    [Fact]
    public async Task MulticastAsync_WhenOneMemberStopsReading_KeepsServingTheOthers()
    {
        using ConnectionHub hub = new();
        InMemoryGroupStore groups = new();
        (Connection healthy, Socket reader) = this.CreateConnectionPair();
        (Connection stuck, _) = this.CreateConnectionPair();
        await groups.AddToGroupAsync("room", stuck);
        await groups.AddToGroupAsync("room", healthy);
        Task received = ReadAsync(reader, (long)PacketCount * LargePacket.Size);

        for (int i = 0; i < PacketCount; i++)
        {
            await hub.MulticastAsync(groups, "room", new LargePacket(), enableEncrypt: false).WaitAsync(s_timeout);
        }

        await received.WaitAsync(s_timeout);
        Assert.False(healthy.IsDisposed);
        Assert.False(stuck.IsDisposed);
    }

    [Fact]
    public async Task MulticastAsync_WhenTheQueueOfAMemberOverflows_DisconnectsOnlyThatMember()
    {
        BroadcastOptions options = ConfigurationManager.Instance.Get<BroadcastOptions>();
        int originalMax = options.MaxPendingPackets;
        int originalGrace = options.SlowConsumerGraceMs;
        options.MaxPendingPackets = 64;
        options.SlowConsumerGraceMs = 500;
        try
        {
            using ConnectionHub hub = new();
            InMemoryGroupStore groups = new();
            (Connection healthy, Socket reader) = this.CreateConnectionPair();
            (Connection stuck, _) = this.CreateConnectionPair();
            TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            stuck.ConnectionClosed += (_, _) => closed.TrySetResult();
            await groups.AddToGroupAsync("room", stuck);
            await groups.AddToGroupAsync("room", healthy);
            Task received = ReadAsync(reader, (long)PacketCount * LargePacket.Size);

            for (int i = 0; i < PacketCount; i++)
            {
                await hub.MulticastAsync(groups, "room", new LargePacket(), enableEncrypt: false).WaitAsync(s_timeout);
            }

            await received.WaitAsync(s_timeout);
            await closed.Task.WaitAsync(s_timeout);
            Assert.False(healthy.IsDisposed);
        }
        finally
        {
            options.MaxPendingPackets = originalMax;
            options.SlowConsumerGraceMs = originalGrace;
        }
    }

    private static async Task ReadAsync(Socket socket, long minimumBytes)
    {
        byte[] buffer = new byte[64 * 1024];
        long total = 0;
        while (total < minimumBytes)
        {
            int read = await socket.ReceiveAsync(buffer);
            Assert.NotEqual(0, read);
            total += read;
        }
    }

    private (Connection Connection, Socket Client) CreateConnectionPair()
    {
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        _resources.Add(listener);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);

        Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 4096 };
        _resources.Add(client);
        client.Connect((IPEndPoint)listener.LocalEndPoint!);

        Socket server = listener.Accept();
        server.SendBufferSize = 4096;
        _resources.Add(server);

        Connection connection = new(server, new StubOpCodeExtractor());
        _resources.Add(connection);
        return (connection, client);
    }

    private sealed class StubOpCodeExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => 0;
    }

    /// <summary>Random bytes, so that LZ4 leaves the frame at its full size.</summary>
    private sealed class LargePacket : IPacket
    {
        public const int Size = 8 * 1024;

        private static readonly byte[] s_payload = CreatePayload();

        public int Length => Size;

        public PacketHeader Header { get; set; }

        public byte[] Serialize() => throw new NotSupportedException();

        public int Serialize(Span<byte> buffer)
        {
            s_payload.CopyTo(buffer);
            return Size;
        }

        private static byte[] CreatePayload()
        {
            byte[] payload = new byte[Size];
            new Random(1).NextBytes(payload);
            payload.AsSpan(0, PacketConstants.HeaderSize).Clear();
            return payload;
        }
    }
}
