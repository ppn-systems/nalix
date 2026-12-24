// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Framework.Injection;
using Nalix.Hosting.Internal;
using Nalix.Network.RateLimiting;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Sessions;
using NSubstitute;
using Nalix.Tests.Shared;
using Xunit;

namespace Nalix.Hosting.Tests.Internal;

[Collection(TestCollections.RealServer)]
public sealed class ServiceRegistrarTests : IDisposable
{
    public ServiceRegistrarTests()
    {
        TestInstances.Clear();

        // The persistence observer snapshots the connection into a pooled attribute map.
        ServiceRegistrar.RegisterObjectPoolManager(new HostingBuilderContext());
    }

    public void Dispose() => TestInstances.Clear();

    [Fact]
    public void WireSessionPersistenceObserver_WhenSessionServiceReplaced_PersistsWithNewService()
    {
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        ISessionService firstService = Substitute.For<ISessionService>();
        ISessionService secondService = Substitute.For<ISessionService>();
        InstanceManager.Instance.Register<IConnectionHub>(hub);
        InstanceManager.Instance.Register<ISessionService>(firstService);
        ServiceRegistrar.WireSessionPersistenceObserver();

        InstanceManager.Instance.Register<ISessionService>(secondService);
        ServiceRegistrar.WireSessionPersistenceObserver();

        hub.ConnectionUnregistered += Raise.Event<Action<IConnection>>(CreateConnection());

        _ = secondService.Received(1).SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>());
        _ = firstService.DidNotReceive().SaveSessionAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void WireSessionPersistenceObserver_WhenNothingChanged_KeepsObserver()
    {
        InstanceManager.Instance.Register<IConnectionHub>(Substitute.For<IConnectionHub>());
        InstanceManager.Instance.Register<ISessionService>(Substitute.For<ISessionService>());
        ServiceRegistrar.WireSessionPersistenceObserver();
        SessionPersistenceObserver? observer = InstanceManager.Instance.GetExistingInstance<SessionPersistenceObserver>();

        ServiceRegistrar.WireSessionPersistenceObserver();

        Assert.NotNull(observer);
        Assert.Same(observer, InstanceManager.Instance.GetExistingInstance<SessionPersistenceObserver>());
    }

    [Fact]
    public void WireSessionPersistenceObserver_WhenObserverRegisteredByUser_KeepsUserObserver()
    {
        IConnectionHub userHub = Substitute.For<IConnectionHub>();
        ISessionService service = Substitute.For<ISessionService>();
        InstanceManager.Instance.Register<IConnectionHub>(Substitute.For<IConnectionHub>());
        InstanceManager.Instance.Register<ISessionService>(service);
        SessionPersistenceObserver userObserver = new(userHub, service);
        InstanceManager.Instance.Register<SessionPersistenceObserver>(userObserver);

        ServiceRegistrar.WireSessionPersistenceObserver();

        Assert.Same(userObserver, InstanceManager.Instance.GetExistingInstance<SessionPersistenceObserver>());
    }

    [Fact]
    public void WireGroupMembershipObserver_WhenRegistryReplaced_RemovesFromNewRegistry()
    {
        IConnectionHub hub = Substitute.For<IConnectionHub>();
        IConnectionGroupRegistry firstRegistry = Substitute.For<IConnectionGroupRegistry>();
        IConnectionGroupRegistry secondRegistry = Substitute.For<IConnectionGroupRegistry>();
        InstanceManager.Instance.Register<IConnectionHub>(hub);
        InstanceManager.Instance.Register<IConnectionGroupRegistry>(firstRegistry);
        ServiceRegistrar.WireGroupMembershipObserver();

        InstanceManager.Instance.Register<IConnectionGroupRegistry>(secondRegistry);
        ServiceRegistrar.WireGroupMembershipObserver();

        IConnection connection = Substitute.For<IConnection>();
        hub.ConnectionUnregistered += Raise.Event<Action<IConnection>>(connection);

        _ = secondRegistry.Received(1).RemoveFromAllGroupsAsync(connection);
        _ = firstRegistry.DidNotReceive().RemoveFromAllGroupsAsync(Arg.Any<IConnection>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void RegisterConnectionGuard_WhenTestInstancesAreCleared_GuardIsDisposed()
    {
        ServiceRegistrar.RegisterConnectionGuard(new HostingBuilderContext());
        ConnectionGuard guard = InstanceManager.Instance.GetExistingInstance<ConnectionGuard>()!;

        TestInstances.Clear();

        // An undisposed guard keeps its file watcher, and with it an inotify instance on Linux.
        _ = Assert.Throws<ObjectDisposedException>(() => guard.BanEndpoint(IPAddress.Parse("192.0.2.1"), TimeSpan.FromMinutes(1)));
    }

    private static IConnection CreateConnection()
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.Attributes.Returns((Nalix.Abstractions.IObjectMap<Nalix.Abstractions.AttributeKey, object>?)null);
        return connection;
    }
}
