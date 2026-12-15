// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Rpc;
using Nalix.Abstractions.Primitives;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Transport.Rpc;
using Xunit;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport.Rpc;

public sealed class RpcClientGeneratorTests
{
    [Fact]
    public void CreateRpcClient_WhenInterfaceIsRpcService_ReturnsGeneratedProxy()
    {
        // Arrange
        TransportSession session = new FakeSession(true);

        // Act
        ITestRpcService client = session.CreateRpcClient<ITestRpcService>();

        // Assert
        Assert.NotNull(client);
        Assert.Equal("TestRpcService_RpcClient", client.GetType().Name);

        // Verify that the generated methods can be called without exception
        RpcCall<TestRpcResponse> call = client.RequestAsync(default);
        Assert.NotNull(call);

        RpcStream<TestRpcStreamResponse> stream = client.StreamAsync(default);
        Assert.NotNull(stream);
    }

    [Fact]
    public void GeneratedClient_WhenCompiled_ExposesExpectedMethodSignatures()
    {
        using FakeSession session = new FakeSession(true);
        ITestRpcService client = session.CreateRpcClient<ITestRpcService>();
        Type clientType = client.GetType();

        Assert.NotNull(clientType.GetMethod("TaskPingAsync", [typeof(TestRpcRequest), typeof(CancellationToken)]));
        Assert.NotNull(clientType.GetMethod(
            "TaskRequestAsync",
            [typeof(TestRpcRequest), typeof(Func<TestRpcResponse, bool>), typeof(CancellationToken)]));
        Assert.NotNull(clientType.GetMethod(
            "RequestWithPredicateAsync",
            [typeof(TestRpcRequest), typeof(Nalix.SDK.Options.RequestOptions), typeof(Func<TestRpcResponse, bool>), typeof(CancellationToken)]));
        Assert.NotNull(clientType.GetMethod(
            "StreamWithPredicateAsync",
            [typeof(TestRpcRequest), typeof(Nalix.SDK.Options.RequestOptions), typeof(Func<TestRpcStreamResponse, bool>), typeof(CancellationToken)]));
    }

    [Fact]
    public async Task GeneratedClient_WithCancellationAndEncrypt_ForwardsArgumentsToSession()
    {
        using CancellationSpySession session = new CancellationSpySession();
        ITestRpcService client = session.CreateRpcClient<ITestRpcService>();
        using CancellationTokenSource cts = new CancellationTokenSource();
        cts.Cancel();

        TestRpcRequest request = Activator.CreateInstance<TestRpcRequest>();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await client.TaskPingAsync(request, cts.Token));
        Assert.Equal(cts.Token, session.LastCancellationToken);

        await client.PingWithEncryptAsync(request, encrypt: true);
        Assert.True(session.LastEncrypt);

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await client.TaskRequestAsync(request, _ => true, cts.Token));

        RpcCall<TestRpcResponse> call = client.RequestWithPredicateAsync(
            request,
            Nalix.SDK.Options.RequestOptions.Default,
            _ => true,
            cts.Token);

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await call.GetResponseAsync());

        RpcStream<TestRpcStreamResponse> stream = client.StreamWithPredicateAsync(
            request,
            Nalix.SDK.Options.RequestOptions.Default,
            _ => true,
            cts.Token);

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (TestRpcStreamResponse _ in stream)
            {
            }
        });
    }

    [Fact]
    public async Task GeneratedClient_SendWithEncryptingOptions_ForwardsEncryptToSendAsync()
    {
        using var session = new CancellationSpySession();
        ITestRpcService client = session.CreateRpcClient<ITestRpcService>();
        TestRpcRequest request = Activator.CreateInstance<TestRpcRequest>();
        Nalix.SDK.Options.RequestOptions encrypting = Nalix.SDK.Options.RequestOptions.Default.WithEncrypt();

        await client.PingWithOptionsAsync(request, encrypting);
        Assert.True(session.LastEncrypt);

        await client.TaskPingWithOptionsAsync(request, encrypting);
        Assert.True(session.LastEncrypt);

        await client.TaskPingWithOptionsAsync(request, encrypting, encrypt: false);
        Assert.False(session.LastEncrypt);
    }

    private sealed class CancellationSpySession : TransportSession
    {
        public CancellationToken LastCancellationToken { get; private set; }
        public bool? LastEncrypt { get; private set; }

        public override Nalix.SDK.Options.TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected { add { } remove { } }
        public override event EventHandler<Exception>? OnDisconnected { add { } remove { } }
        public override event EventHandler<Nalix.Abstractions.IBufferLease>? OnMessageReceived { add { } remove { } }
        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;
        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(Nalix.Abstractions.Networking.Packets.IPacket packet, CancellationToken ct = default)
        {
            this.LastCancellationToken = ct;
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public override Task SendAsync(Nalix.Abstractions.Networking.Packets.IPacket packet, bool? encrypt = null, CancellationToken ct = default)
        {
            this.LastEncrypt = encrypt;
            this.LastCancellationToken = ct;
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
        {
            this.LastEncrypt = encrypt;
            this.LastCancellationToken = ct;
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public override void ResetSequenceCounters() { }
        protected override void Dispose(bool disposing) { }
    }
}
