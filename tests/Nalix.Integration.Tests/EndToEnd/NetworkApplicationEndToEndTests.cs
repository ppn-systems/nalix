// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Network.Protocols;
using Nalix.Runtime.Dispatching;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Tests.Shared;

namespace Nalix.Integration.Tests.EndToEnd;

[Collection(TestCollections.NetworkConfig)]
public sealed class NetworkApplicationEndToEndTests : IDisposable
{
    private readonly NetworkConfigSnapshot _configSnapshot = new();
    private readonly string _certPath = Path.Combine(Path.GetTempPath(), $"nalix-host-e2e-{Guid.NewGuid():N}.private");

    public NetworkApplicationEndToEndTests() => File.WriteAllText(_certPath, new string('a', 64));

    public void Dispose()
    {
        _configSnapshot.Dispose();
        try
        {
            if (File.Exists(_certPath))
            {
                File.Delete(_certPath);
            }
        }
        catch (IOException)
        {
        }

        InstanceManager.Instance.Clear(dispose: false);
    }

    [Fact]
    public void Serialize_WithHeaderOpCode_WritesOpCodeAtOffsetZero()
    {
        using HostingScanAttributedPacket pkt = new() { Value = 42 };
        PacketHeader h = pkt.Header;
        h.OpCode = 0x1234;
        pkt.Header = h;

        byte[] bytes = pkt.Serialize();
        ushort readOpCode = BitConverter.ToUInt16(bytes, 0);

        Assert.Equal(pkt.Header.OpCode, readOpCode);
    }

    [Fact]
    public async Task Activate_WithTcpClientSendingPacket_ProcessesPacket()
    {
        IntegrationTestController.ReceivedCount = 0;
        IntegrationTestProtocol.ProcessedCount = 0;

        int port = GetFreePort();
        NullLogger logger = NullLogger.Instance;

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.UseLogger(logger);
        _ = builder.UseSecureConnections(_certPath);
        _ = builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        _ = builder.MapHandlers<IntegrationTestController>();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();

        try
        {
            TransportOptions options = new()
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                CompressionEnabled = false
            };
            using TcpSession client = new(options);

            await client.ConnectAsync();

            using HostingScanAttributedPacket pkt = new() { Value = 42 };
            PacketHeader h2 = pkt.Header;
            h2.OpCode = 0x1234;
            pkt.Header = h2;

            await client.SendAsync(pkt, ct: default);

            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            try
            {
                while (IntegrationTestProtocol.ProcessedCount < 1 && !cts.IsCancellationRequested)
                {
                    await Task.Delay(100, cts.Token);
                }
            }
            catch (TaskCanceledException)
            {
            }

            Assert.Equal(1, IntegrationTestProtocol.ProcessedCount);

            await client.DisconnectAsync();
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    private static int GetFreePort() => TestPorts.Next();
}
