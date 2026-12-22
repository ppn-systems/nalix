// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Buffers;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Connections;
using Nalix.Network.RateLimiting;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Sessions;

namespace Nalix.Hosting.Internal;

internal static class ServiceRegistrar
{
    // The hub and service (or registry) each observer created here was subscribed with. InstanceManager is
    // process-wide, so a later UseConnectionHub/UseSessionService (another builder, or a restart in the same
    // process) replaces them while the observer keeps listening to the old hub and writing to the old target.
    private static readonly ConditionalWeakTable<SessionPersistenceObserver, ObserverBinding> s_sessionObserverBindings = new();
    private static readonly ConditionalWeakTable<GroupMembershipObserver, ObserverBinding> s_groupObserverBindings = new();

    private sealed record ObserverBinding(IConnectionHub Hub, object Target);

    public static void RegisterPacketRegistry()
    {
        if (PacketRegistry.IsBuilt)
        {
            return;
        }

        PacketRegistry.Build();
    }

    public static void RegisterHandler(
        PacketDispatchOptions<IPacket> dispatchOptions,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
        Type handlerType, Func<object> factory)
    {
        ArgumentNullException.ThrowIfNull(dispatchOptions);
        ArgumentNullException.ThrowIfNull(handlerType);

        _ = dispatchOptions.WithHandler(handlerType, factory);
    }

    public static void RegisterLogger(HostingBuilderContext state) => InstanceManager.Instance.Register<ILogger>(state.Logger);

    public static void RegisterSessions()
    {
        ISessionService? service = InstanceManager.Instance.GetExistingInstance<ISessionService>();

        if (service == null)
        {
            ISessionFactory? factory = InstanceManager.Instance.GetExistingInstance<ISessionFactory>();
            ISessionStore? store = InstanceManager.Instance.GetExistingInstance<ISessionStore>();
            ISessionPersistencePolicy? policy = InstanceManager.Instance.GetExistingInstance<ISessionPersistencePolicy>();

#pragma warning disable CA2000 // Dispose objects before losing scope
            service = new SessionService(factory, store, policy);
#pragma warning restore CA2000 // Dispose objects before losing scope
            try
            {
                InstanceManager.Instance.Register<ISessionService>(service);
            }
            catch
            {
                if (service is IDisposable disposable)
                {
                    disposable.Dispose();
                }
                throw;
            }
        }

        WireSessionPersistenceObserver();
    }

    public static void RegisterGroups()
    {
        IConnectionGroupRegistry? registry = InstanceManager.Instance.GetExistingInstance<IConnectionGroupRegistry>();

        if (registry == null)
        {
#pragma warning disable CA2000 // Dispose objects before losing scope
            registry = new InMemoryGroupStore();
#pragma warning restore CA2000 // Dispose objects before losing scope
            InstanceManager.Instance.Register<IConnectionGroupRegistry>(registry);
        }

        WireGroupMembershipObserver();
    }

    /// <summary>
    /// Creates the session persistence observer once both the session service and a connection hub exist, and
    /// recreates it when either was replaced since. Safe to call repeatedly; it is a no-op until the hub is registered.
    /// </summary>
    public static void WireSessionPersistenceObserver()
    {
        ISessionService? service = InstanceManager.Instance.GetExistingInstance<ISessionService>();
        if (service == null)
        {
            return;
        }

        IConnectionHub? hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
        SessionPersistenceObserver? existing = InstanceManager.Instance.GetExistingInstance<SessionPersistenceObserver>();
        if (existing != null && !IsBoundToOther(s_sessionObserverBindings, existing, hub, service))
        {
            return;
        }

        if (hub is not null)
        {
#pragma warning disable CA2000 // Dispose objects before losing scope
            SessionPersistenceObserver observer = new(hub, service);
#pragma warning restore CA2000 // Dispose objects before losing scope
            s_sessionObserverBindings.AddOrUpdate(observer, new ObserverBinding(hub, service));

            // Replacing the registration disposes a stale observer, which unsubscribes it from the old hub.
            InstanceManager.Instance.Register<SessionPersistenceObserver>(observer);
        }
    }

    /// <summary>
    /// Creates the group membership observer once both the group registry and a connection hub exist, and
    /// recreates it when either was replaced since. Safe to call repeatedly; it is a no-op until the hub is registered.
    /// </summary>
    public static void WireGroupMembershipObserver()
    {
        IConnectionGroupRegistry? registry = InstanceManager.Instance.GetExistingInstance<IConnectionGroupRegistry>();
        if (registry == null)
        {
            return;
        }

        IConnectionHub? hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
        GroupMembershipObserver? existing = InstanceManager.Instance.GetExistingInstance<GroupMembershipObserver>();
        if (existing != null && !IsBoundToOther(s_groupObserverBindings, existing, hub, registry))
        {
            return;
        }

        if (hub is not null)
        {
#pragma warning disable CA2000 // Dispose objects before losing scope
            GroupMembershipObserver observer = new(hub, registry);
#pragma warning restore CA2000 // Dispose objects before losing scope
            s_groupObserverBindings.AddOrUpdate(observer, new ObserverBinding(hub, registry));

            // Replacing the registration disposes a stale observer, which unsubscribes it from the old hub.
            InstanceManager.Instance.Register<GroupMembershipObserver>(observer);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="observer"/> was created here for a hub or target other than
    /// the ones registered now. An observer registered by user code is left alone.
    /// </summary>
    private static bool IsBoundToOther<TObserver>(
        ConditionalWeakTable<TObserver, ObserverBinding> bindings, TObserver observer, IConnectionHub? hub, object target)
        where TObserver : class
        => bindings.TryGetValue(observer, out ObserverBinding? binding)
            && (!ReferenceEquals(binding.Hub, hub) || !ReferenceEquals(binding.Target, target));

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "On successful registration InstanceManager owns the SessionService lifetime; registration failure disposes the local instance.")]
    public static void RegisterConnectionHub(HostingBuilderContext state)
    {
        if (state.HasCustomConnectionHub || InstanceManager.Instance.GetExistingInstance<IConnectionHub>() != null)
        {
            return;
        }

        ConnectionHub hub = new();
        try
        {
            InstanceManager.Instance.Register<IConnectionHub>(hub);
            InstanceManager.Instance.Register<IConnectionBroadcaster>(hub);
        }
        catch
        {
            hub.Dispose();
            throw;
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "On successful registration InstanceManager owns the SessionService lifetime; registration failure disposes the local instance.")]
    public static void RegisterConnectionGuard(HostingBuilderContext state)
    {
        if (state.HasCustomConnectionGuard || InstanceManager.Instance.GetExistingInstance<IConnectionGuard>() != null)
        {
            return;
        }

        ConnectionGuard guard = new();
        try
        {
            InstanceManager.Instance.Register<IConnectionGuard>(guard);

            if (!InstanceManager.Instance.HasInstance<IProofOfWorkPolicy>())
            {
                InstanceManager.Instance.Register<IProofOfWorkPolicy>(guard);
            }

            // Also expose the concrete type so code resolving ConnectionGuard directly
            // gets the same instance the listeners use (not a second, differently-configured one).
            InstanceManager.Instance.Register<ConnectionGuard>(guard);
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "On successful registration InstanceManager owns the SessionService lifetime; registration failure disposes the local instance.")]
    public static void RegisterBufferPoolManager(HostingBuilderContext state)
    {
        if (state.HasCustomBufferPoolManager || InstanceManager.Instance.GetExistingInstance<IBufferPoolManager>() != null)
        {
            return;
        }

        BufferPoolManager manager = new();
        try
        {
            InstanceManager.Instance.Register<IBufferPoolManager>(manager);
            InstanceManager.Instance.Register<BufferPoolManager>(manager);
        }
        catch
        {
            manager.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Registers the default object pool manager unless another one is in place, and always leaves
    /// <see cref="ObjectPoolManager.Shared"/> configured: the pools inside the framework use it whichever manager
    /// the application chose.
    /// </summary>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The manager is ObjectPoolManager.Shared, which lives as long as the process.")]
    public static void RegisterObjectPoolManager(HostingBuilderContext state)
    {
        IObjectPoolManager? registered = InstanceManager.Instance.GetExistingInstance<IObjectPoolManager>();
        ObjectPoolManager shared = EnsureSharedObjectPoolManager(registered as ObjectPoolManager);

        if (registered is not null and not ObjectPoolManager && !InstanceManager.Instance.HasInstance<ObjectPoolManager>())
        {
            // Class only: the default must not take the IObjectPoolManager slot, which would also dispose the
            // custom manager. The second call puts the custom manager back as the reported one.
            InstanceManager.Instance.RegisterForClassOnly<ObjectPoolManager>(shared);
            InstanceManager.Instance.Register<IObjectPoolManager>(registered);
        }

        if (state.HasCustomObjectPoolManager || registered is not null)
        {
            return;
        }

        InstanceManager.Instance.Register<ObjectPoolManager>(shared);
        InstanceManager.Instance.Register<IObjectPoolManager>(shared);
    }

    /// <summary>
    /// Returns <see cref="ObjectPoolManager.Shared"/>, configuring it first when nothing has: with
    /// <paramref name="registered"/> when the application registered a concrete manager, otherwise with a default one.
    /// </summary>
    private static ObjectPoolManager EnsureSharedObjectPoolManager(ObjectPoolManager? registered)
    {
        try
        {
            return ObjectPoolManager.Shared;
        }
        catch (InvalidOperationException)
        {
            ObjectPoolManager manager = registered ?? new ObjectPoolManager();
            ObjectPoolManager.Configure(manager);
            return manager;
        }
    }
}
