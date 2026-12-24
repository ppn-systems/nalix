// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Environment.Fragments;
using Nalix.Environment.Memory;
using Nalix.Network.Connections;
using Nalix.Network.Options;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Protocols;

/// <summary>
/// What a protocol's report says against what the test's own frame processor and clients counted over real sockets.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.AsyncCallback)]
public sealed class ProtocolMessageCountTests
{
    private static readonly byte[] s_message = [1, 2, 3, 4, 5, 6, 7, 8];

    public static TheoryData<TransportKind, int, int> Traffic()
    {
        TheoryData<TransportKind, int, int> data = [];
        foreach (TransportKind kind in Enum.GetValues<TransportKind>())
        {
            data.Add(kind, 5, 3);
            data.Add(kind, 4, 0);
            data.Add(kind, 0, 3);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Traffic))]
    public async Task WriteReportData_AfterTrafficBothWays_ReportsReceivedAndSentSeparately(TransportKind kind, int received, int sent)
    {
        using CountingProtocol protocol = new();
        using ProtocolServer server = new(kind, protocol);
        (ITestClient client, IConnection connection) = await server.ConnectAsync();

        for (int i = 0; i < received; i++)
        {
            await client.SendAsync(s_message);
        }

        await Wait.UntilAsync(() => protocol.Frames == received);
        for (int i = 0; i < sent; i++)
        {
            await connection.Transport.SendAsync(s_message);
        }

        await client.ReceiveAsync(sent);
        await Wait.UntilAsync(() => ProtocolCounts.Read(protocol).Sent >= sent);

        Assert.Equal(new ProtocolCounts((ulong)received, sent, 0), ProtocolCounts.Read(protocol));
        Assert.Equal((ulong)received, protocol.TotalMessages);
        Assert.Contains($"Total Messages Sent     : {sent}", protocol.GenerateReport(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteReportData_WithAProxyProtocolConnection_CountsItsMessagesAndErrors()
    {
        using ConfigurationOptionsScope<ProxyProtocolOptions> proxy = new();
        proxy.Options.Enabled = true;
        proxy.Options.RequireTrustedProxy = true;
        using CountingProtocol protocol = new();
        using ProtocolServer server = new(TransportKind.Tcp, protocol, proxied: true);
        (ITestClient client, IConnection connection) = await server.ConnectAsync();
        Assert.Equal("203.0.113.7", connection.NetworkEndpoint.Address);

        for (int i = 0; i < 3; i++)
        {
            await client.SendAsync(s_message);
        }

        await Wait.UntilAsync(() => protocol.Frames == 3);
        await connection.Transport.SendAsync(s_message);
        await connection.Transport.SendAsync(s_message);
        connection.IncrementErrorCount();
        await client.ReceiveAsync(2);
        await Wait.UntilAsync(() => ProtocolCounts.Read(protocol).Sent >= 2);

        Assert.Equal(new ProtocolCounts(3, 2, 1), ProtocolCounts.Read(protocol));
    }

    [Fact]
    public async Task TotalMessages_WhenAMessageArrivesInFragments_CountsItOnce()
    {
        using CountingProtocol protocol = new();
        using ProtocolServer server = new(TransportKind.Tcp, protocol);
        (ITestClient client, _) = await server.ConnectAsync();

        for (ushort i = 0; i < 3; i++)
        {
            byte[] chunk = new byte[FragmentHeader.WireSize + 10];
            new FragmentHeader(streamId: 1, chunkIndex: i, totalChunks: 3, isLast: i == 2).WriteTo(chunk);
            await client.SendAsync(chunk);
        }

        await Wait.UntilAsync(() => protocol.Frames == 1);
        Assert.Equal(30, protocol.LastFrameLength);

        // A message behind the fragments: once it arrived, everything before it was handled.
        await client.SendAsync(s_message);
        await Wait.UntilAsync(() => protocol.Frames == 2);

        Assert.Equal(2UL, protocol.TotalMessages);
    }

    [Fact]
    public async Task WriteReportData_AfterABatchedSend_CountsEveryMessageAsSent()
    {
        const int Batch = 5;
        using CountingProtocol protocol = new();
        using ProtocolServer server = new(TransportKind.Tcp, protocol);
        (ITestClient client, IConnection connection) = await server.ConnectAsync();

        IBufferLease[] frames = [.. Enumerable.Range(0, Batch).Select(_ => BufferLease.CopyFrom(s_message))];
        try
        {
            await connection.Transport.SendAsyncCore(frames.AsMemory());
        }
        finally
        {
            foreach (IBufferLease frame in frames)
            {
                frame.Dispose();
            }
        }

        await client.ReceiveAsync(Batch);
        await Wait.UntilAsync(() => ProtocolCounts.Read(protocol).Sent >= Batch);

        Assert.Equal(new ProtocolCounts(0, Batch, 0), ProtocolCounts.Read(protocol));
    }

    [Fact]
    public async Task WriteReportData_AfterABroadcast_CountsOneSentPerClientAndNoneReceived()
    {
        const int Clients = 4;
        using CountingProtocol protocol = new();
        using ProtocolServer server = new(TransportKind.Tcp, protocol);
        ITestClient[] clients = new ITestClient[Clients];
        for (int i = 0; i < Clients; i++)
        {
            (clients[i], _) = await server.ConnectAsync();
        }

        await Wait.UntilAsync(() => server.Hub.Count == Clients);
        await server.Hub.BroadcastAsync(s_message, new BytesSender());
        foreach (ITestClient client in clients)
        {
            await client.ReceiveAsync(1);
        }

        await Wait.UntilAsync(() => ProtocolCounts.Read(protocol).Sent >= Clients);
        Assert.Equal(new ProtocolCounts(0, Clients, 0), ProtocolCounts.Read(protocol));
    }

    [Fact]
    public async Task TotalMessages_WhenTheFrameIsRefusedByAFullPendingBudget_CountsADroppedPacketInstead()
    {
        int budget = ConfigurationManager.Instance.Get<NetworkCallbackOptions>().MaxPerConnectionPendingPackets;
        using ManualResetEventSlim gate = new();
        using CountingProtocol protocol = new(inlineProcessing: false);
        protocol.OnFrame = _ => gate.Wait(ProtocolServer.Timeout);
        using ProtocolServer server = new(TransportKind.Tcp, protocol);
        (ITestClient client, IConnection connection) = await server.ConnectAsync();
        IConnectionTrafficMetrics traffic = (IConnectionTrafficMetrics)connection;

        try
        {
            for (int i = 0; i < budget + 1; i++)
            {
                await client.SendAsync(s_message);
            }

            await Wait.UntilAsync(() => traffic.PacketsDropped == 1);
        }
        finally
        {
            gate.Set();
        }

        await Wait.UntilAsync(() => protocol.Frames == budget);

        Assert.Equal((ulong)budget, protocol.TotalMessages);
        Assert.Equal(1, traffic.PacketsDropped);
        Assert.Equal(budget + 1, (int)protocol.TotalMessages + (int)traffic.PacketsDropped);
    }

    [Fact]
    public async Task TotalMessages_WithTwoListeners_NeverCountsIntoTheOtherProtocol()
    {
        using CountingProtocol first = new();
        using CountingProtocol second = new();
        using ProtocolServer firstServer = new(TransportKind.Tcp, first);
        using ProtocolServer secondServer = new(TransportKind.Tcp, second);
        (ITestClient firstClient, IConnection firstConnection) = await firstServer.ConnectAsync();
        (ITestClient secondClient, IConnection secondConnection) = await secondServer.ConnectAsync();

        await firstClient.SendAsync(s_message);
        await firstClient.SendAsync(s_message);
        await secondClient.SendAsync(s_message);
        await firstConnection.Transport.SendAsync(s_message);
        await secondConnection.Transport.SendAsync(s_message);
        await secondConnection.Transport.SendAsync(s_message);
        secondConnection.IncrementErrorCount();

        await Wait.UntilAsync(() => first.Frames == 2 && second.Frames == 1);
        await firstClient.ReceiveAsync(1);
        await secondClient.ReceiveAsync(2);
        await Wait.UntilAsync(() => ProtocolCounts.Read(first).Sent >= 1 && ProtocolCounts.Read(second).Sent >= 2);

        Assert.Equal(new ProtocolCounts(2, 1, 0), ProtocolCounts.Read(first));
        Assert.Equal(new ProtocolCounts(1, 2, 1), ProtocolCounts.Read(second));
    }

    [Fact]
    public async Task OnFrameReceived_WhenTheBackingServedAListenerBefore_CountsNowhere()
    {
        using CountingProtocol protocol = new();
        using ProtocolServer server = new(TransportKind.Tcp, protocol);
        (_, IConnection accepted) = await server.ConnectAsync();
        FieldInfo field = typeof(Connection).GetField("_backing", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object used = field.GetValue(accepted)!;
        accepted.Dispose();
        await Wait.UntilAsync(() => field.GetValue(accepted) is null);

        using LoopbackPairs pairs = new();
        Connection? reused = null;
        for (int i = 0; i < 2_000 && reused is null; i++)
        {
            Connection candidate = pairs.Connect(protocol);
            if (ReferenceEquals(field.GetValue(candidate), used))
            {
                reused = candidate;
            }
        }

        Assert.NotNull(reused);
        int frames = 0;
        reused.MessageProcessing += (_, _) => frames++;
        reused.MessageProcessed += protocol.PostProcessMessage;
        ProtocolCounts before = ProtocolCounts.Read(protocol);

        _ = reused.OnFrameReceived(BufferLease.CopyFrom(s_message));
        reused.IncrementErrorCount();
        await Wait.UntilAsync(() => Volatile.Read(ref frames) == 1);

        ProtocolCounts after = ProtocolCounts.Read(protocol);
        Assert.Equal(before.Messages, after.Messages);
        Assert.Equal(before.Errors, after.Errors);
    }

    [Fact]
    public async Task WriteReportData_WhileConnectionsReceiveAndSend_IsValidNeverFallsAndEndsExact()
    {
        const int Clients = 4;
        const int PerClient = 200;
        using CountingProtocol protocol = new();
        protocol.OnFrame = args =>
        {
            args.Connection.Transport.Send(s_message);
            if (args.Lease!.Span[0] == 0)
            {
                args.Connection.IncrementErrorCount();
            }
        };
        using ProtocolServer server = new(TransportKind.Tcp, protocol);
        ITestClient[] clients = new ITestClient[Clients];
        for (int i = 0; i < Clients; i++)
        {
            (clients[i], _) = await server.ConnectAsync();
        }

        using CancellationTokenSource stop = new();
        int reports = 0;
        Task reader = Task.Factory.StartNew(
            () =>
            {
                ProtocolCounts last = default;
                while (!stop.IsCancellationRequested || reports == 0)
                {
                    // Read throws on invalid JSON.
                    ProtocolCounts now = ProtocolCounts.Read(protocol);
                    Assert.True(
                        now.Messages >= last.Messages && now.Sent >= last.Sent && now.Errors >= last.Errors,
                        $"a figure fell: {last} then {now}");
                    last = now;
                    reports++;
                }
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAll(clients.Select(client => Task.Run(async () =>
        {
            for (int i = 0; i < PerClient; i++)
            {
                // Every 20th frame records one error: 10 per connection, below the disconnect threshold.
                await client.SendAsync([(byte)(i % 20 == 0 ? 0 : 1), 2, 3, 4, 5, 6, 7, 8]);
                await client.ReceiveAsync(1);
            }
        })));

        await Wait.UntilAsync(() => ProtocolCounts.Read(protocol).Sent >= Clients * PerClient);
        await stop.CancelAsync();
        await reader.WaitAsync(ProtocolServer.Timeout);

        Assert.Equal(new ProtocolCounts(Clients * PerClient, Clients * PerClient, Clients * PerClient / 20), ProtocolCounts.Read(protocol));
    }

    private readonly struct BytesSender : IConnectionSender<byte[]>
    {
        public ValueTask SendAsync(IConnection connection, ref byte[] state, CancellationToken ct)
            => connection.Transport.SendAsync(state, ct);
    }
}
