// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Framework.Injection;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Sessions;
using Nalix.Hosting.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Hosting.Tests;

/// <summary>
/// HOST-02 reproducers. <c>UseSessions()</c> and <c>UseGroups()</c> run at builder time and only create
/// their disconnect observers when an <see cref="IConnectionHub"/> is already registered. The default hub
/// is registered later, inside <c>PrepareCallbacks</c> during <c>ActivateAsync()</c>, and nothing revisits the
/// observer wiring afterwards. With the default hub the observers are never created.
/// </summary>
[Collection(TestCollections.RealServer)]
[Trait("Category", "Audit")]
public sealed class NetworkApplicationBuilderHubObserverTests : IDisposable
{
    public NetworkApplicationBuilderHubObserverTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!Nalix.Codec.DataFrames.PacketRegistry.IsBuilt)
        {
            Nalix.Codec.DataFrames.PacketRegistry.Build();
        }

        // Start from a clean singleton state so the builder sees no pre-registered hub.
        InstanceManager.Instance.Clear(dispose: false);
    }

    public void Dispose() => InstanceManager.Instance.Clear(dispose: false);

    // Control: with a hub supplied up front, the observer is wired at builder time and is present.
    [Fact]
    public async Task UseGroups_WithCustomHub_WiresMembershipObserver()
    {
        int port = TestUtils.GetFreePort();

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseConnectionHub(new Nalix.Network.Connections.ConnectionHub());
        builder.UseGroups();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        try
        {
            Assert.NotNull(InstanceManager.Instance.GetExistingInstance<GroupMembershipObserver>());
        }
        finally
        {
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }

    // A second builder in the same process (InstanceManager is process-wide) brings its own hub. The observer
    // created for the first hub must not keep the second hub's disconnects from being persisted.
    [Fact]
    public void UseSessions_WhenConnectionHubReplacedByLaterBuilder_PersistsDisconnectsOfNewHub()
    {
        IConnectionHub firstHub = Substitute.For<IConnectionHub>();
        IConnectionHub secondHub = Substitute.For<IConnectionHub>();
        ISessionService service = Substitute.For<ISessionService>();
        InstanceManager.Instance.Register<ISessionService>(service);

        using (NetworkApplication first = NetworkApplication.CreateBuilder().UseConnectionHub(firstHub).UseSessions().Build())
        {
        }

        using NetworkApplication second = NetworkApplication.CreateBuilder().UseConnectionHub(secondHub).UseSessions().Build();

        IConnection connection = Substitute.For<IConnection>();
        connection.Attributes.Returns((Nalix.Abstractions.IObjectMap<Nalix.Abstractions.AttributeKey, object>?)null);

        secondHub.ConnectionUnregistered += Raise.Event<Action<IConnection>>(connection);
        _ = service.Received(1).SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>());

        // The observer of the replaced hub is gone, so the old hub no longer saves anything.
        service.ClearReceivedCalls();
        firstHub.ConnectionUnregistered += Raise.Event<Action<IConnection>>(connection);
        _ = service.DidNotReceive().SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void UseGroups_WhenConnectionHubReplacedByLaterBuilder_RemovesDisconnectsOfNewHubFromGroups()
    {
        IConnectionHub firstHub = Substitute.For<IConnectionHub>();
        IConnectionHub secondHub = Substitute.For<IConnectionHub>();
        IConnectionGroupRegistry registry = Substitute.For<IConnectionGroupRegistry>();
        InstanceManager.Instance.Register<IConnectionGroupRegistry>(registry);

        _ = NetworkApplication.CreateBuilder().UseConnectionHub(firstHub).UseGroups();
        _ = NetworkApplication.CreateBuilder().UseConnectionHub(secondHub).UseGroups();

        IConnection connection = Substitute.For<IConnection>();
        secondHub.ConnectionUnregistered += Raise.Event<Action<IConnection>>(connection);
        _ = registry.Received(1).RemoveFromAllGroupsAsync(connection);

        // The observer of the replaced hub is gone, so the old hub no longer touches the registry.
        registry.ClearReceivedCalls();
        firstHub.ConnectionUnregistered += Raise.Event<Action<IConnection>>(connection);
        _ = registry.DidNotReceive().RemoveFromAllGroupsAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>());
    }

    // HOST-02a: with the default hub, UseGroups() must still wire the membership observer once the host is
    // active. Currently the observer is never created, so disconnected connections keep their group memberships.
    [Fact]
    public async Task UseGroups_WithDefaultHub_WiresMembershipObserverOnActivation()
    {
        int port = TestUtils.GetFreePort();

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseGroups();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        try
        {
            Assert.NotNull(InstanceManager.Instance.GetExistingInstance<GroupMembershipObserver>());
        }
        finally
        {
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }

    // HOST-02b: same defect for session persistence. With the default hub, sessions are never saved on
    // disconnect, so a later resume cannot find them.
    [Fact]
    public async Task UseSessions_WithDefaultHub_WiresPersistenceObserverOnActivation()
    {
        int port = TestUtils.GetFreePort();

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseSessions();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        try
        {
            Assert.NotNull(InstanceManager.Instance.GetExistingInstance<SessionPersistenceObserver>());
        }
        finally
        {
            await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        }
    }
}
