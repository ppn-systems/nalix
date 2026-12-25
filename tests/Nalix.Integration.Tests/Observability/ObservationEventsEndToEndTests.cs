// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nalix.Codec.DataFrames;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Integration.Tests.TestSupport;
using Nalix.Observability;
using Nalix.Observability.Contracts;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Tests.Shared;
using Xunit;

namespace Nalix.Integration.Tests.Observability;

/// <summary>
/// A failing handler of a real server shows up in the <c>Events</c> section a client asks for.
/// </summary>
[Collection(TestCollections.ObservationEvents)]
public sealed class ObservationEventsEndToEndTests : IDisposable
{
    private const int Failures = 5;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(15);
    private readonly string _certificatePath = Path.Combine(Path.GetTempPath(), $"nalix-events-{Guid.NewGuid():N}.private");

    public ObservationEventsEndToEndTests()
    {
        File.WriteAllText(_certificatePath, "0000000000000000000000000000000000000000000000000000000000000001");
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        DropEvents();
    }

    public void Dispose()
    {
        DropEvents();
        File.Delete(_certificatePath);
        TestInstances.Clear();
    }

    [Fact]
    public async Task RuntimeObservation_AfterRequestsThatFail_ReportsOneGroupWithoutAnAddress()
    {
        ushort port = (ushort)TestPorts.Next();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.UseSecureConnections(_certificatePath);
        _ = builder.UseObservability(options => options.HistoryEnabled = false);
        _ = builder.MapHandlers(typeof(FailingHandlers));
        _ = builder.MapTcp<DefaultProtocol>().OnPort(port).Bind();
        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(s_timeout);

        using TcpSession client = new(new TransportOptions { Address = "127.0.0.1", Port = port, CompressionEnabled = false });
        await client.ConnectAsync().WaitAsync(s_timeout);
        await client.HandshakeAsync().AsTask().WaitAsync(s_timeout);
        ObservabilityAccess access = PacketBase<ObservabilityAccess>.Create();
        access.Initialize(ObservabilityAccessStage.REQUEST, accessKey: ObservabilityKey.Current);
        _ = await client.RequestAsync<ObservabilityAccess>(access, RequestOptions.Default.WithTimeout(5_000).WithEncrypt())
            .AsTask().WaitAsync(s_timeout);
        long before = (await ReadEventsAsync(client)).GetProperty("Errors").GetInt64();

        for (int i = 0; i < Failures; i++)
        {
            await client.SendAsync(new FailingPacket { Sequence = i }, encrypt: false).WaitAsync(s_timeout);
        }

        JsonElement events = await ReadEventsAsync(client);
        for (long deadline = System.Environment.TickCount64 + 10_000;
             events.GetProperty("Errors").GetInt64() - before < Failures && System.Environment.TickCount64 < deadline;
             events = await ReadEventsAsync(client))
        {
            await Task.Delay(20);
        }

        Assert.Equal(Failures, events.GetProperty("Errors").GetInt64() - before);
        JsonElement group = Assert.Single(
            events.GetProperty("Groups").EnumerateArray(),
            static g => g.GetProperty("Event").GetString() == "handler-failed");
        Assert.Equal(Failures, group.GetProperty("Count").GetInt64());
        Assert.Equal("System.InvalidOperationException", group.GetProperty("Exception").GetString());
        Assert.DoesNotContain("203.0.113.7", events.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", events.GetRawText(), StringComparison.Ordinal);
    }

    private static async Task<JsonElement> ReadEventsAsync(TcpSession client)
    {
        RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
        request.Initialize(RuntimeObservationStage.REQUEST, RuntimeObservationTargets.EVENTS);
        using RuntimeObservation response = await client
            .RequestAsync<RuntimeObservation>(request, RequestOptions.Default.WithTimeout(5_000).WithEncrypt())
            .AsTask().WaitAsync(s_timeout);

        using JsonDocument document = JsonDocument.Parse(response.ObservationData);
        return document.RootElement.GetProperty(RuntimeObservationSections.Events).Clone();
    }

    // The memory belongs to the process: only a call with events disabled drops it.
    private static void DropEvents()
    {
        string key = Path.Combine(Path.GetTempPath(), $"nalix-events-{Guid.NewGuid():N}.key");
        _ = NetworkApplication.CreateBuilder().UseObservability(options =>
        {
            options.PrivateKeyPath = key;
            options.HistoryEnabled = false;
            options.EventsEnabled = false;
        });
        File.Delete(key);
    }
}
