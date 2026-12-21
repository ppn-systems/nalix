// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Memory;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

/// <summary>
/// Runs alone (the collection is not parallelized): the payload limit is read from the shared options when a
/// <see cref="SocketConnection"/> is created, so no other test may create one while the limit is changed.
/// </summary>
[Collection(TestCollections.AsyncCallback)]
public sealed class SocketConnectionVarIntPayloadLimitTests
{
    [Fact]
    public async Task BeginReceive_WhenMaxPayloadSizeIsIntMaxValue_AcceptsAFrameLargerThanTheReceiveBuffer()
    {
        // The instance is created by hand and never disposed, so it never reaches the pool with this limit.
        SocketConnection connection;
        using (ConfigurationOptionsScope<VarIntFramingOptions> scope = new())
        {
            scope.Options.MaxPayloadSize = int.MaxValue;
            connection = new SocketConnection();
        }

        using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndPoint!, TestContext.Current.CancellationToken);
        using Socket server = await listener.AcceptAsync(TestContext.Current.CancellationToken);

        Mock<IConnection> owner = new();
        owner.Setup(m => m.NetworkEndpoint).Returns(new Mock<INetworkEndpoint>().Object);
        connection.Initialize(server, owner.Object);
        connection.SetFraming(TransportFraming.VarIntLengthPrefixed);
        connection.LastPingTime = 0;
        connection.BeginReceive(CancellationToken.None);

        // Larger than the initial receive buffer, so the loop has to grow it before the frame is complete.
        byte[] payload = new byte[20_000];
        byte[] header = new byte[Leb128.MaxByteCount];
        int headerLength = Leb128.Write(header, (uint)payload.Length);
        _ = await client.SendAsync(header.AsMemory(0, headerLength), SocketFlags.None, TestContext.Current.CancellationToken);
        _ = await client.SendAsync(payload, SocketFlags.None, TestContext.Current.CancellationToken);

        // A dispatched frame refreshes LastPingTime; a refused one ends the receive loop.
        Stopwatch elapsed = Stopwatch.StartNew();
        while (connection.LastPingTime == 0 && connection.ReceiveLoopTask is { IsCompleted: false } && elapsed.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        connection.LastPingTime.Should().BeGreaterThan(0, "a frame within MaxPayloadSize must be dispatched, not end the connection");
        connection.ReceiveLoopTask!.IsCompleted.Should().BeFalse();
    }
}
