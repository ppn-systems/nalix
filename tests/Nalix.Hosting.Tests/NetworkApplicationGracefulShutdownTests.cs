// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Environment.Configuration;
using Nalix.Hosting;
using Nalix.Hosting.Options;
using Nalix.Network.Protocols;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.Hosting.Tests.TestSupport;

namespace Nalix.Hosting.Tests;

[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationGracefulShutdownTests : IDisposable
{
    public NetworkApplicationGracefulShutdownTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!Nalix.Codec.DataFrames.PacketRegistry.IsBuilt)
        {
            Nalix.Codec.DataFrames.PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task Deactivate_WithActiveConnections_CompletesWithinBoundedTime()
    {
        int port = TestUtils.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        List<TcpSession> clients = [];
        try
        {
            for (int i = 0; i < 3; i++)
            {
                TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
                await session.ConnectAsync().WaitAsync(TestUtils.Timeout);
                clients.Add(session);
            }

            foreach (TcpSession c in clients)
            {
                Assert.True(c.IsConnected);
            }

            using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task deactivate = app.DeactivateAsync(cts.Token);
            Task completed = await Task.WhenAny(deactivate, Task.Delay(TimeSpan.FromSeconds(15)));

            Assert.Same(deactivate, completed);
            await deactivate; // Propagate any exception; must not hang or throw past this point.
        }
        finally
        {
            foreach (TcpSession c in clients)
            {
                c.Dispose();
            }
        }
    }

    [Fact]
    public async Task DeactivateAsync_WhenPacketIsInFlight_DeliversItsReplyBeforeClosingTheConnection()
    {
        HostingOptions hostingOptions = ConfigurationManager.Instance.Get<HostingOptions>();
        int originalDrain = hostingOptions.GracefulDrainTimeoutMs;
        hostingOptions.GracefulDrainTimeoutMs = 5_000;

        using BlockingReplyProtocol protocol = new();
        try
        {
            int port = TestUtils.GetFreePort();
            NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
            builder.MapTcp<BlockingReplyProtocol>().WithFactory(_ => protocol).OnPort((ushort)port);

            using NetworkApplication app = builder.Build();
            await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

            using Socket client = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(new IPEndPoint(IPAddress.Loopback, port));
            _ = client.Send([10, 0, 1, 2, 3, 4, 5, 6, 7, 8]);
            Assert.True(protocol.Entered.Wait(TestUtils.Timeout), "the packet must reach the handler");

            // The first frame can reach the handler while the listener is still inside OnAccept, before it adds the
            // connection to the hub; the drain only sees registered connections, so wait for that first.
            IConnectionHub hub = Assert.IsAssignableFrom<IConnectionHub>(
                Nalix.Framework.Injection.InstanceManager.Instance.GetExistingInstance<IConnectionHub>());
            using (CancellationTokenSource registered = new(TestUtils.Timeout))
            {
                while (hub.Count == 0)
                {
                    await Task.Delay(10, registered.Token);
                }
            }

            // The handler is still running when shutdown starts; the graceful drain must let it reply.
            Task deactivate = app.DeactivateAsync();
            protocol.Release.Set();
            await deactivate.WaitAsync(TimeSpan.FromSeconds(15));

            client.ReceiveTimeout = 5_000;
            byte[] reply = new byte[16];
            int read = client.Receive(reply);

            Assert.Equal([5, 0, 0xAB, 0xCD, 0xEF], reply[..read]);
        }
        finally
        {
            protocol.Release.Set();
            hostingOptions.GracefulDrainTimeoutMs = originalDrain;
        }
    }

    /// <summary>Replies to the first frame only once <see cref="Release"/> is set.</summary>
    public sealed class BlockingReplyProtocol : Protocol
    {
        private readonly PassThroughFrameProcessor _frameProcessor;

        public BlockingReplyProtocol()
        {
            _frameProcessor = new PassThroughFrameProcessor(this);
            this.KeepConnectionOpen = true;
            this.SetConnectionAcceptance(true);
        }

        public ManualResetEventSlim Entered { get; } = new(false);

        public ManualResetEventSlim Release { get; } = new(false);

        public override IFrameProcessor FrameProcessor => _frameProcessor;

        public override IOpCodeExtractor OpCodeExtractor { get; } = new ZeroOpCodeExtractor();

        public override void ProcessMessage(object? sender, IConnectionEventArgs args)
        {
            this.Entered.Set();
            _ = this.Release.Wait(TimeSpan.FromSeconds(10));
            args.Connection.Transport.Send(new byte[] { 0xAB, 0xCD, 0xEF });
        }

        private sealed class PassThroughFrameProcessor(Protocol protocol) : IFrameProcessor
        {
            public void ProcessFrame(object? sender, IConnectionEventArgs args) => protocol.ProcessMessage(sender, args);
        }

        private sealed class ZeroOpCodeExtractor : IOpCodeExtractor
        {
            public ushort Extract(ReadOnlySpan<byte> payload) => 0;
        }
    }

    public void Dispose() => Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);
}
