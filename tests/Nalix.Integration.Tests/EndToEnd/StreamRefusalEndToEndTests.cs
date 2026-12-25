// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Runtime.Middleware.Standard;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Tests.Shared;
using Xunit;

namespace Nalix.Integration.Tests.EndToEnd;

/// <summary>Streams the server refuses, read with the default options: every one ends, with the refusal.</summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class StreamRefusalEndToEndTests : IDisposable
{
    private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(10);
    private readonly NetworkConfigSnapshot _configSnapshot = new();

    public StreamRefusalEndToEndTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    public void Dispose()
    {
        _configSnapshot.Dispose();
        TestInstances.Clear();
    }

    [Fact]
    public async Task StreamAsync_WhenClientLacksThePermission_ThrowsRequestRejectedException()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await StartServerAsync(port);
        using TcpSession client = await ConnectAsync(port);

        (List<int> received, RequestRejectedException refusal) = await ReadAsync(client, new ForbiddenStreamRequest());

        Assert.Empty(received);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, refusal.Reason);
        Assert.Equal(ForbiddenStreamRequest.OpCode, refusal.OpCode);
    }

    [Fact]
    public async Task StreamAsync_WhenHandlerThrowsBeforeItsFirstItem_ThrowsRequestRejectedException()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await StartServerAsync(port);
        using TcpSession client = await ConnectAsync(port);

        (List<int> received, RequestRejectedException refusal) = await ReadAsync(client, new FaultingStreamRequest());

        Assert.Empty(received);
        Assert.Equal(FaultingStreamRequest.OpCode, refusal.OpCode);
    }

    [Fact]
    public async Task StreamAsync_WhenHandlerThrowsAfterTwoItems_YieldsTheFirstAndThrows()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await StartServerAsync(port);
        using TcpSession client = await ConnectAsync(port);

        (List<int> received, RequestRejectedException refusal) = await ReadAsync(client, new FaultingStreamRequest { Items = 2 });

        // The server looks one item ahead, so the second one is still with it when the handler throws.
        Assert.Equal([0], received);
        Assert.Equal(FaultingStreamRequest.OpCode, refusal.OpCode);
    }

    [Fact]
    public async Task StreamAsync_WhenHandlerRunsIntoItsTimeLimit_ThrowsRequestRejectedException()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await StartServerAsync(port);
        using TcpSession client = await ConnectAsync(port);

        (List<int> received, RequestRejectedException refusal) = await ReadAsync(client, new SlowStreamRequest());

        Assert.Empty(received);
        Assert.Equal(ProtocolReason.TIMEOUT, refusal.Reason);
        Assert.True(refusal.IsRetryable);
        Assert.Equal(0, refusal.OpCode);
    }

    [Fact]
    public async Task StreamAsync_WhenRateLimited_ThrowsRequestRejectedException()
    {
        ushort port = (ushort)TestPorts.Next();
        await using NetworkApplication app = await StartServerAsync(port);
        using TcpSession client = await ConnectAsync(port);
        using CancellationTokenSource cts = new(s_deadline);
        await foreach (RefusalStreamItem item in client.StreamAsync<RefusalStreamItem>(new LimitedStreamRequest(), ct: cts.Token))
        {
            item.Dispose();
        }

        (List<int> received, RequestRejectedException refusal) = await ReadAsync(client, new LimitedStreamRequest());

        Assert.Empty(received);
        Assert.Equal(ProtocolReason.RATE_LIMITED, refusal.Reason);
        Assert.Equal(LimitedStreamRequest.OpCode, refusal.OpCode);
    }

    private static async Task<NetworkApplication> StartServerAsync(ushort port)
    {
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.ConfigureDispatchOptions(options => options
            .WithMiddleware(new PermissionMiddleware())
            .WithMiddleware(new RateLimitMiddleware())
            .WithMiddleware(new TimeoutMiddleware()));
        _ = builder.MapHandlers(typeof(StreamRefusalHandlers));
        _ = builder.MapTcp<DefaultProtocol>().OnPort(port).Bind();

        NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(s_deadline);
        return app;
    }

    private static async Task<TcpSession> ConnectAsync(ushort port)
    {
        TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = port });
        await client.ConnectAsync().WaitAsync(s_deadline);
        return client;
    }

    // The token is the deadline: a stream the refusal did not end fails the test instead of hanging it.
    private static async Task<(List<int> Received, RequestRejectedException Refusal)> ReadAsync(TcpSession client, IPacket request)
    {
        using CancellationTokenSource cts = new(s_deadline);
        List<int> received = [];

        RequestRejectedException refusal = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
        {
            await foreach (RefusalStreamItem item in client.StreamAsync<RefusalStreamItem>(request, ct: cts.Token))
            {
                received.Add(item.Index);
                item.Dispose();
            }
        });

        return (received, refusal);
    }
}
