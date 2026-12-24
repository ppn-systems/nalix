// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Protocols;

/// <summary>Which failures <c>TotalErrors</c> of a protocol counts, each once, over real sockets.</summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.AsyncCallback)]
public sealed class ProtocolConnectionErrorTests
{
    private static readonly byte[] s_message = [1, 2, 3, 4, 5, 6, 7, 8];

    [Theory]
    [InlineData(TransportKind.Tcp, true)]
    [InlineData(TransportKind.Tcp, false)]
    [InlineData(TransportKind.WebSocket, true)]
    [InlineData(TransportKind.Datagram, false)]
    public async Task TotalErrors_WhenAnExceptionLeavesTheFrameProcessor_CountsOne(TransportKind kind, bool inline)
    {
        using CountingProtocol protocol = new(inlineProcessing: inline);
        protocol.OnFrame = args =>
        {
            if (args.Lease!.Span[0] == 0)
            {
                throw new InvalidOperationException("frame processing failed");
            }
        };
        using ProtocolServer server = new(kind, protocol);
        (ITestClient client, IConnection connection) = await server.ConnectAsync();

        await client.SendAsync([0, 2, 3, 4, 5, 6, 7, 8]);
        await Wait.UntilAsync(() => protocol.TotalErrors >= 1);
        await client.SendAsync(s_message);
        await Wait.UntilAsync(() => protocol.Frames == 2);

        Assert.Equal(1UL, protocol.TotalErrors);
        Assert.Equal(2UL, protocol.TotalMessages);
        Assert.Equal(0, connection.ErrorCount);
    }

    [Fact]
    public async Task TotalErrors_WhenAcceptingFails_CountsOne()
    {
        using CountingProtocol protocol = new();
        protocol.OnValidate = () => throw new InvalidOperationException("validation failed");
        using ProtocolServer server = new(TransportKind.Tcp, protocol);

        (_, IConnection connection) = await server.ConnectAsync();
        await Wait.UntilAsync(() => connection.IsDisposed);

        Assert.Equal(1UL, protocol.TotalErrors);
    }

    [Theory]
    [InlineData(TransportKind.Tcp)]
    [InlineData(TransportKind.WebSocket)]
    [InlineData(TransportKind.Datagram)]
    public async Task TotalErrors_WhenPostProcessingFails_CountsOneAndTheMessageStaysSent(TransportKind kind)
    {
        using CountingProtocol protocol = new();
        protocol.OnSent = () => throw new InvalidOperationException("post-processing failed");
        using ProtocolServer server = new(kind, protocol);
        (_, IConnection connection) = await server.ConnectAsync();

        await connection.Transport.SendAsync(s_message);
        await Wait.UntilAsync(() => connection.IsDisposed);

        Assert.Equal(1UL, protocol.TotalErrors);
        Assert.Equal(1, ProtocolCounts.Read(protocol).Sent);
    }

    [Theory]
    [InlineData(TransportKind.Tcp)]
    [InlineData(TransportKind.WebSocket)]
    [InlineData(TransportKind.Datagram)]
    public async Task TotalErrors_OverSeveralConnections_IsTheSumOfTheirErrorsPlusTheOthersAfterTheyClose(TransportKind kind)
    {
        using CountingProtocol protocol = new();
        protocol.OnFrame = _ => throw new InvalidOperationException("frame processing failed");
        using ProtocolServer server = new(kind, protocol);
        int[] errorsPerConnection = [2, 1, 3];
        (ITestClient Client, IConnection Connection)[] peers = new (ITestClient, IConnection)[errorsPerConnection.Length];
        for (int i = 0; i < peers.Length; i++)
        {
            peers[i] = await server.ConnectAsync();
            for (int error = 0; error < errorsPerConnection[i]; error++)
            {
                peers[i].Connection.IncrementErrorCount();
            }
        }

        // One failure that no connection records.
        await peers[0].Client.SendAsync(s_message);
        await Wait.UntilAsync(() => protocol.TotalErrors >= 7);
        int recorded = peers.Sum(peer => peer.Connection.ErrorCount);

        foreach ((_, IConnection connection) in peers)
        {
            connection.Disconnect();
        }

        await Wait.UntilAsync(() => peers.All(peer => peer.Connection.IsDisposed));
        Assert.Equal(6, recorded);
        Assert.Equal((ulong)recorded + 1, protocol.TotalErrors);
    }
}
