// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net.Sockets;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Hosting;
using Nalix.Network.Options;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.Hosting.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Hosting.Tests;

[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationLifecycleTests : IDisposable
{
    public NetworkApplicationLifecycleTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!Nalix.Codec.DataFrames.PacketRegistry.IsBuilt)
        {
            Nalix.Codec.DataFrames.PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task BuildRunDispose_RoundTrip_Succeeds()
    {
        int port = TestUtils.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);

        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
        await client.ConnectAsync().WaitAsync(TestUtils.Timeout);
        Assert.True(client.IsConnected);
        await client.DisconnectAsync().WaitAsync(TestUtils.Timeout);

        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
    }

    [Fact]
    public async Task Run_WhenTokenIsCancelled_ShutsDownGracefully()
    {
        int port = TestUtils.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);

        using NetworkApplication app = builder.Build();
        using CancellationTokenSource cts = new CancellationTokenSource();

        Task runTask = app.RunAsync(cts.Token);

        // Wait until the listener is actually accepting.
        using (TcpSession probe = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port }))
        {
            await probe.ConnectAsync().WaitAsync(TestUtils.Timeout);
            await probe.DisconnectAsync().WaitAsync(TestUtils.Timeout);
        }

        cts.Cancel();

        Task completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(runTask, completed);
        await runTask.WaitAsync(TestUtils.Timeout); // Should complete without throwing (OperationCanceledException swallowed internally).
    }

    [Fact]
    public async Task Run_WhenApplicationIsDisposed_EndsWithoutThrowing()
    {
        int port = TestUtils.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);

        NetworkApplication app = builder.Build();
        using CancellationTokenSource cts = new();

        Task runTask = app.RunAsync(cts.Token);

        // Wait until the listener is actually accepting.
        using (TcpSession probe = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port }))
        {
            await probe.ConnectAsync().WaitAsync(TestUtils.Timeout);
            await probe.DisconnectAsync().WaitAsync(TestUtils.Timeout);
        }

        // The application is disposed (e.g. an `await using` scope ends) before the run token fires.
        await app.DisposeAsync();
        bool endedWithDispose = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5))) == runTask;

        cts.Cancel();
        Exception? error = await Record.ExceptionAsync(() => runTask.WaitAsync(TestUtils.Timeout));

        Assert.Null(error);
        Assert.True(endedWithDispose, "RunAsync kept running after the application was disposed.");
    }

    // The protocol is created before its listener; when the listener constructor throws, the protocol is not yet
    // tracked by the application, so the failed start must dispose it.
    [Fact]
    public async Task ActivateAsync_WhenListenerCannotBeCreated_DisposesProtocol()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapWebSocket<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort()).WithFactory(_ => protocol);

        // A bearer token shorter than 16 characters makes the WebSocket listener constructor reject its options.
        NetworkWebSocketOptions wsOptions = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string originalToken = wsOptions.DevOpsBearerToken;
        wsOptions.DevOpsBearerToken = "short";

        try
        {
            using NetworkApplication app = builder.Build();

            _ = await Assert.ThrowsAsync<ValidationException>(() => app.ActivateAsync().WaitAsync(TestUtils.Timeout));
        }
        finally
        {
            wsOptions.DevOpsBearerToken = originalToken;
        }

        protocol.Received(1).Dispose();
    }

    // Listeners are created per activation, grouped by transport whatever the order of the Map* calls.
    [Fact]
    public async Task ActivateAsync_WhenTransportsAreMappedInMixedOrder_CreatesListenersInTransportOrder()
    {
        List<string> created = [];
        IProtocol Create(string name)
        {
            created.Add(name);
            return Substitute.For<IProtocol>();
        }

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.AddListener(() =>
        {
            created.Add("custom");
            return Substitute.For<IListener>();
        });
        builder.MapDatagram<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort()).WithFactory(_ => Create("datagram"));
        builder.MapWebSocket<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort()).WithFactory(_ => Create("websocket"));
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort()).WithFactory(_ => Create("tcp-1"));
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort()).WithFactory(_ => Create("tcp-2"));

        using NetworkApplication app = builder.Build();
        Assert.Empty(created);

        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        Assert.Equal(["tcp-1", "tcp-2", "websocket", "datagram", "custom"], created);
    }

    [Fact]
    public async Task StartStopStart_OnSamePort_Succeeds()
    {
        int port = TestUtils.GetFreePort();

        NetworkApplicationBuilder builder1 = NetworkApplication.CreateBuilder();
        builder1.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        using (NetworkApplication app1 = builder1.Build())
        {
            await app1.ActivateAsync().WaitAsync(TestUtils.Timeout);
            await app1.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }

        NetworkApplicationBuilder builder2 = NetworkApplication.CreateBuilder();
        builder2.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        using (NetworkApplication app2 = builder2.Build())
        {
            // Must not throw "address already in use" — the previous listener released the port.
            await app2.ActivateAsync().WaitAsync(TestUtils.Timeout);

            using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
            await client.ConnectAsync().WaitAsync(TestUtils.Timeout);
            Assert.True(client.IsConnected);
            await client.DisconnectAsync().WaitAsync(TestUtils.Timeout);

            await app2.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }

    [Fact]
    public async Task BindSamePort_TwoApps_FailsClearly()
    {
        int port = TestUtils.GetFreePort();

        NetworkApplicationBuilder builder1 = NetworkApplication.CreateBuilder();
        builder1.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        using NetworkApplication app1 = builder1.Build();
        await app1.ActivateAsync().WaitAsync(TestUtils.Timeout);

        try
        {
            NetworkApplicationBuilder builder2 = NetworkApplication.CreateBuilder();
            builder2.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
            using NetworkApplication app2 = builder2.Build();

            SocketException error = await Assert.ThrowsAsync<SocketException>(() => app2.ActivateAsync().WaitAsync(TestUtils.Timeout));
            Assert.Equal(SocketError.AddressAlreadyInUse, error.SocketErrorCode);
        }
        finally
        {
            await app1.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }

    [Fact]
    public async Task MapTcpAndDatagram_OnSamePort_AcceptsTcpConnection()
    {
        int port = TestUtils.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        builder.MapDatagram<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        try
        {
            using TcpSession tcp = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
            await tcp.ConnectAsync().WaitAsync(TestUtils.Timeout);
            Assert.True(tcp.IsConnected);
            await tcp.DisconnectAsync().WaitAsync(TestUtils.Timeout);
        }
        finally
        {
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }

    public void Dispose() => Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);
}
