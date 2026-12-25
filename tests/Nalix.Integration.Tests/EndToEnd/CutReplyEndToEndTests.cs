// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Options;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Tests.Shared;
using Xunit;

namespace Nalix.Integration.Tests.EndToEnd;

/// <summary>A reply that <see cref="PacketTimeoutAttribute"/> ends while it is being written closes the connection.</summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class CutReplyEndToEndTests : IDisposable
{
    /// <summary>No fragment of the reply has more bytes than this in front of its text.</summary>
    private const int HeaderBytes = 64;

    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);

    public CutReplyEndToEndTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    public void Dispose() => TestInstances.Clear();

    [Fact]
    public async Task ReplyAsync_WhenPacketTimeoutEndsABlockedWrite_ClosesBehindTheCutFrame()
    {
        using NetworkConfigSnapshot snapshot = await NetworkConfigSnapshot.CaptureAfterHostingBootstrapAsync();
        NetworkSocketOptions options = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        int bufferSize = options.BufferSize;
        options.BufferSize = 4096;
        try
        {
            ushort port = (ushort)TestPorts.Next();
            PacketDispatchOptions<IPacket>? dispatch = null;
            NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
            _ = builder.ConfigureDispatchOptions(o => dispatch = o.WithMiddleware(new TimeoutMiddleware()));
            _ = builder.MapHandlers(typeof(CutReplyHandlers));
            _ = builder.MapTcp<DefaultProtocol>().OnPort(port).Bind();
            await using NetworkApplication app = builder.Build();
            await app.ActivateAsync().WaitAsync(s_deadline);

            using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                ReceiveBufferSize = 4096,
                ReceiveTimeout = (int)s_deadline.TotalMilliseconds
            };
            client.Connect(IPAddress.Loopback, port);
            Send(client, new EchoPacket { Sequence = 1 }.Serialize());

            // The client reads nothing until the server has given the connection up: a read before that would make room,
            // and the blocked write could still come to its end.
            IConnectionHub hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>()!;
            Assert.True(SpinWait.SpinUntil(() => hub.Count == 1, s_deadline));
            Assert.True(SpinWait.SpinUntil(() => hub.Count == 0 && dispatch!.CaptureStatistics().Timeouts > 0, s_deadline));
            byte[] received = ReadToEnd(client);

            AssertCutReply(received);
            Assert.Equal(1, dispatch!.CaptureStatistics().Timeouts);
        }
        finally
        {
            options.BufferSize = bufferSize;
        }
    }

    private static void Send(Socket client, byte[] packet)
    {
        byte[] frame = new byte[packet.Length + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)frame.Length);
        packet.CopyTo(frame, 2);
        _ = client.Send(frame);
    }

    /// <summary>
    /// Some fragments of the reply, at most a part of one more, then nothing. Behind a fragment's few header bytes there
    /// is only text, so the TIMEOUT directive, or anything else written after the cut, would show.
    /// </summary>
    private static void AssertCutReply(ReadOnlySpan<byte> received)
    {
        Assert.InRange(received.Length, HeaderBytes, 999_999);
        byte[] alphabet = Encoding.ASCII.GetBytes(CutReplyHandlers.Alphabet);
        while (!received.IsEmpty)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(received);
            Assert.True(length > HeaderBytes, "every frame is a fragment of the reply");

            ReadOnlySpan<byte> frame = received[..Math.Min(length, received.Length)];
            Assert.Equal(-1, frame[Math.Min(HeaderBytes, frame.Length)..].IndexOfAnyExcept(alphabet));
            received = received[frame.Length..];
        }
    }

    private static byte[] ReadToEnd(Socket client)
    {
        List<byte> received = [];
        byte[] buffer = new byte[65_536];
        int read;
        while ((read = client.Receive(buffer)) > 0)
        {
            received.AddRange(buffer.AsSpan(0, read));
        }

        return [.. received];
    }
}
