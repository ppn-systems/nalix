// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Security;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Hosting;
using Nalix.Runtime.Dispatching;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.Hosting.Tests.TestSupport;

namespace Nalix.Hosting.Tests;

[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationBuilderHandlersTests : IDisposable
{
    public NetworkApplicationBuilderHandlersTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!Nalix.Codec.DataFrames.PacketRegistry.IsBuilt)
        {
            Nalix.Codec.DataFrames.PacketRegistry.Build();
        }
    }

    [PacketHandler("HandlerScan")]
    [Nalix.Abstractions.Injection.Injectable]
    public sealed class HandlerScanController
    {
        public static int ReceivedCount;

        [PacketPermission(PermissionLevel.NONE)]
        [PacketOpcode(8888)]
        public void Handle(IPacketContext<HandlerScanPacket> context) => Interlocked.Increment(ref ReceivedCount);
    }

    [Fact]
    public async Task MapHandlers_RegisteredHandler_ReceivesDispatchedPacket()
    {
        HandlerScanController.ReceivedCount = 0;
        int port = TestUtils.GetFreePort();

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        builder.MapHandlers<HandlerScanController>();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        try
        {
            using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
            await client.ConnectAsync().WaitAsync(TestUtils.Timeout);

            using HandlerScanPacket pkt = new() { Value = 1 };
            Nalix.Abstractions.Primitives.PacketHeader h = pkt.Header;
            h.OpCode = 8888;
            pkt.Header = h;

            await client.SendAsync(pkt, ct: default);

            using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (HandlerScanController.ReceivedCount < 1 && !cts.IsCancellationRequested)
            {
                await Task.Delay(50, cts.Token);
            }

            Assert.Equal(1, HandlerScanController.ReceivedCount);
        }
        finally
        {
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }

    // The constructor parameter is an options type (ConfigurationLoader), which comes from the configuration.
    [PacketHandler("OptionsInjected")]
    [Nalix.Abstractions.Injection.Injectable]
    public sealed class OptionsInjectedController(Nalix.Framework.Options.SnowflakeOptions options)
    {
        public static int ReceivedCount;

        [PacketPermission(PermissionLevel.NONE)]
        [PacketOpcode(8901)]
        public void Handle(IPacketContext<ProbePacket> context)
        {
            if (options is not null)
            {
                _ = Interlocked.Increment(ref ReceivedCount);
            }
        }
    }

    [Fact]
    public async Task MapHandlers_WhenControllerConstructorTakesOptions_DispatchesToController()
    {
        OptionsInjectedController.ReceivedCount = 0;

        int count = await ProbeDispatch.SendProbeAsync<OptionsInjectedController>(
            8901, () => OptionsInjectedController.ReceivedCount);

        Assert.Equal(1, count);
    }

    [Fact]
    public async Task MapHandlers_SameTypeTwice_ActivatesAndDispatchesOnce()
    {
        HandlerScanController.ReceivedCount = 0;
        int port = TestUtils.GetFreePort();

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        builder.MapHandlers<HandlerScanController>();
        builder.MapHandlers<HandlerScanController>();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        try
        {
            using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });
            await client.ConnectAsync().WaitAsync(TestUtils.Timeout);

            using HandlerScanPacket pkt = new() { Value = 1 };
            Nalix.Abstractions.Primitives.PacketHeader h = pkt.Header;
            h.OpCode = 8888;
            pkt.Header = h;
            await client.SendAsync(pkt, ct: default);

            using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (HandlerScanController.ReceivedCount < 1 && !cts.IsCancellationRequested)
            {
                await Task.Delay(50, cts.Token);
            }

            await Task.Delay(200);
            Assert.Equal(1, HandlerScanController.ReceivedCount);
        }
        finally
        {
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }

    [PacketHandler("HandlerScanDup1")]
    [Nalix.Abstractions.Injection.Injectable]
    public sealed class DupHandlerA
    {
        [PacketPermission(PermissionLevel.NONE)]
        [PacketOpcode(7777)]
        public void Handle(IPacketContext<HandlerScanPacket> context) { }
    }

    [PacketHandler("HandlerScanDup2")]
    [Nalix.Abstractions.Injection.Injectable]
    public sealed class DupHandlerB
    {
        [PacketPermission(PermissionLevel.NONE)]
        [PacketOpcode(7777)]
        public void Handle(IPacketContext<HandlerScanPacket> context) { }
    }

    [Fact]
    public void MapHandlers_DuplicateOpcodeAcrossHandlers_ThrowsAtRegistration()
    {
        // Documented/observed behavior: registering a second handler for an opcode
        // already claimed by another controller fails fast with InternalErrorException,
        // rather than silently overwriting ("last wins"). See
        // PacketDispatchOptions<TPacket>.RegisterHandler in
        // src/Nalix.Runtime/Dispatching/Options/PacketDispatchOptions.PublicMethods.cs (~line 262).
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapHandlers<DupHandlerA>();

        _ = Assert.Throws<InternalErrorException>(() => builder.MapHandlers<DupHandlerB>());
    }

    public sealed class NoHandlerMethodsController
    {
        public void NotAHandler() { }
    }

    [Fact]
    public void MapHandlers_TypeWithNoValidHandlerMethod_ThrowsClearError()
    {
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();

        // Not annotated with [PacketHandler] / no source-generated registrar -> must fail
        // clearly, not silently register zero handlers.
        _ = Assert.Throws<InternalErrorException>(() => builder.MapHandlers<NoHandlerMethodsController>());
    }

    public void Dispose() => Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);
}
