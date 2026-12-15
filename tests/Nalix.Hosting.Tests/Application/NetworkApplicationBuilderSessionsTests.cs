// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Framework.Injection;
using Nalix.Hosting.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Hosting.Tests.Application;

[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationBuilderSessionsTests : IDisposable
{
    public NetworkApplicationBuilderSessionsTests()
    {
        if (!Nalix.Codec.DataFrames.PacketRegistry.IsBuilt)
        {
            Nalix.Codec.DataFrames.PacketRegistry.Build();
        }

        // Start without a session service, store or factory left behind by another test.
        InstanceManager.Instance.Clear(dispose: false);
    }

    public void Dispose() => InstanceManager.Instance.Clear(dispose: false);

    [Fact]
    public async Task UseSessionStore_WhenCalledAfterUseSessions_IsUsedBySessionService()
    {
        ISessionStore store = Substitute.For<ISessionStore>();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort());
        _ = builder.UseSessions();
        _ = builder.UseSessionStore(store);

        using NetworkApplication app = builder.Build();
        ISessionService? service = InstanceManager.Instance.GetExistingInstance<ISessionService>();

        Assert.NotNull(service);
        _ = await service.ConsumeAsync(42);
        _ = await store.Received(1).ConsumeAsync(42, Arg.Any<Func<SessionEntry, bool>?>(), Arg.Any<CancellationToken>());
    }
}
