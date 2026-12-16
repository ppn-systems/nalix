// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions;
using Nalix.Abstractions.Injection;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Codec.Security.Datagram;
using Nalix.Environment.Configuration;
using Nalix.Environment.Configuration.Binding;
using Nalix.Environment.Memory;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Buffers;
using Nalix.Framework.Memory.Objects;
using Nalix.Hosting.Internal;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Datagram;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Network.RateLimiting;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Routing;

namespace Nalix.Hosting;

/// <summary>
/// Builds a <see cref="NetworkApplication"/> using Microsoft-style fluent configuration.
/// </summary>
public sealed class NetworkApplicationBuilder : INetworkApplicationBuilder
{
    #region Fields

    internal readonly HostingBuilderContext _state;

    #endregion Fields

    #region Constructors

    internal NetworkApplicationBuilder(HostingBuilderContext state) => _state = state ?? throw new ArgumentNullException(nameof(state));

    #endregion Constructors

    #region Configuration Methods

    /// <inheritdoc />
    public INetworkApplicationBuilder Configure<TOptions>(Action<TOptions> configure)
        where TOptions : ConfigurationLoader, new()
    {
        ArgumentNullException.ThrowIfNull(configure);

        TOptions? appliedTo = null;
        DateTime appliedToLoadTime = default;

        _state.Options.Add(new OptionsConfiguration(
            typeof(TOptions),
            apply: () =>
            {
                TOptions options = ConfigurationManager.Instance.Get<TOptions>();

                // Build and every activation call this, but the callback may not be idempotent
                // (o.X += n), so run it once per loaded state: again only after the instance was
                // replaced or re-bound from the INI file (which discards the earlier changes).
                if (!ReferenceEquals(options, appliedTo) || options.LastInitializationTime != appliedToLoadTime)
                {
                    configure(options);
                    appliedTo = options;
                    appliedToLoadTime = options.LastInitializationTime;
                }
            },
            validate: static () =>
            {
                TOptions options = ConfigurationManager.Instance.Get<TOptions>();

                // Validate on every call, not only after the callback ran: if an earlier Build or activation
                // threw here, the same invalid values must be rejected again instead of being accepted.
                if (options is IValidatableConfiguration validatable)
                {
                    validatable.Validate();
                }

                ConfigurationManager.Instance.MarkManuallyConfigured<TOptions>();
            }));

        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder ConfigureDispatchOptions(Action<PacketDispatchOptions<IPacket>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        _state.PacketDispatchOptionsConfigurators.Add(configure);
        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder ConfigureDispatch(Func<Action<PacketDispatchOptions<IPacket>>, IPacketDispatch> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _state.CustomDispatchFactory = factory;
        return this;
    }

    #endregion Configuration Methods

    #region APIs Using Registered Services

    /// <inheritdoc />
    public INetworkApplicationBuilder UseLogger(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        InstanceManager.Instance.Register<ILogger>(logger);
        _state.Logger = logger;

        // A previous UseLogger call left a subscribed channel behind; drop it so each event is logged once.
        Bootstrap.DiagnosticChannel?.Dispose();
        Bootstrap.DiagnosticChannel = new DiagnosticChannel(logger);
        Bootstrap.DiagnosticChannel.Subscribe();

        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder UseConnectionHub(IConnectionHub connectionHub)
    {
        ArgumentNullException.ThrowIfNull(connectionHub);

        _state.HasCustomConnectionHub = true;
        InstanceManager.Instance.Register<IConnectionHub>(connectionHub);

        if (connectionHub is ConnectionHub concrete)
        {
            InstanceManager.Instance.Register<ConnectionHub>(concrete);
        }

        if (connectionHub is IConnectionBroadcaster broadcaster)
        {
            InstanceManager.Instance.Register<IConnectionBroadcaster>(broadcaster);
        }

        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder UseConnectionGuard(IConnectionGuard connectionGuard)
    {
        ArgumentNullException.ThrowIfNull(connectionGuard);

        _state.HasCustomConnectionGuard = true;
        InstanceManager.Instance.Register<IConnectionGuard>(connectionGuard);

        if (connectionGuard is ConnectionGuard concrete)
        {
            InstanceManager.Instance.Register<ConnectionGuard>(concrete);
        }

        if (connectionGuard is IProofOfWorkPolicy policy)
        {
            InstanceManager.Instance.Register<IProofOfWorkPolicy>(policy);
        }

        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder UseBufferPoolManager(IBufferPoolManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        _state.HasCustomBufferPoolManager = true;
        InstanceManager.Instance.Register<IBufferPoolManager>(manager);

        if (manager is BufferPoolManager concrete)
        {
            InstanceManager.Instance.Register<BufferPoolManager>(concrete);
        }

        return this;
    }

    /// <summary>
    /// Explicitly registers a <see cref="IObjectPoolManager"/> instance to be used by the application.
    /// </summary>
    /// <param name="manager">The manager instance to use.</param>
    /// <returns>The current builder instance.</returns>
    public INetworkApplicationBuilder UseObjectPoolManager(IObjectPoolManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        _state.HasCustomObjectPoolManager = true;
        InstanceManager.Instance.Register<IObjectPoolManager>(manager);

        if (manager is ObjectPoolManager concrete)
        {
            InstanceManager.Instance.Register<ObjectPoolManager>(concrete);
            ObjectPoolManager.Configure(concrete);
        }

        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder RegisterScoped<TService>(Func<IPacketScope, TService> factory) where TService : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        ScopedServiceRegistry.Instance.RegisterScoped(factory);
        return this;
    }

    #endregion APIs Using Registered Services

    #region APIs

    /// <inheritdoc />
    public INetworkApplicationBuilder MapHandlers<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicMethods)] THandler>()
        where THandler : class
    {
#pragma warning disable CA2263 // Factory is Func<object>; generic overload not applicable
        Type handlerType = typeof(THandler);
        object factory() => InstanceManager.Instance.CreateInstanceWithInjection(handlerType);

        this.ValidateHandlerRegistration(handlerType, factory);
        this.AddOrReplaceHandler(new HandlerDescriptor(handlerType, factory));
#pragma warning restore CA2263

        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder MapHandlers<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] THandler>(Func<THandler> factory) where THandler : class
    {
        ArgumentNullException.ThrowIfNull(factory);

        Type handlerType = typeof(THandler);
        object objectFactory() => factory();

        this.ValidateHandlerRegistration(handlerType, objectFactory);
        this.AddOrReplaceHandler(new HandlerDescriptor(handlerType, objectFactory));
        return this;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder MapHandlers(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicMethods)] Type controllerType)
    {
        ArgumentNullException.ThrowIfNull(controllerType);

        object factory() => InstanceManager.Instance.CreateInstanceWithInjection(controllerType);

        this.ValidateHandlerRegistration(controllerType, factory);
        this.AddOrReplaceHandler(new HandlerDescriptor(controllerType, factory));
        return this;
    }

    /// <inheritdoc />
    public IProtocolBindingBuilder MapTcp<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProtocol>()
        where TProtocol : class, IProtocol
    {
        ProtocolBindingBuilder builder = new(this);

        _state.TcpBindings.Add(new TcpProtocolBinding(
            typeof(TProtocol),
            dispatch => builder.Factory is not null
                ? builder.Factory(dispatch)
                : this.CreateProtocol<TProtocol>(dispatch),
            Port: null,
            BindingBuilder: builder));

        return builder;
    }

    /// <inheritdoc />
    public IProtocolBindingBuilder MapDatagram<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProtocol>()
        where TProtocol : class, IProtocol
    {
        // Ticket requests are answered by a single IDatagramTicketIssuer, so a second datagram listener would never
        // get a session.
        if (_state.DatagramBindings.Count > 0)
        {
            throw new InvalidOperationException("MapDatagram can be called once per application: datagram tickets are issued by a single listener.");
        }

        ProtocolBindingBuilder builder = new(this);

        _state.DatagramBindings.Add(new DatagramProtocolBinding(
            typeof(TProtocol),
            dispatch => builder.Factory is not null
                ? builder.Factory(dispatch)
                : this.CreateProtocol<TProtocol>(dispatch),
            builder));

        _ = this.MapHandlers(typeof(DatagramTicketHandlers));

        return builder;
    }

    /// <inheritdoc />
    public INetworkApplicationBuilder AddListener(Func<IListener> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _state.CustomListeners.Add(factory);
        return this;
    }

    /// <inheritdoc />
    public IWebSocketBindingBuilder MapWebSocket<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProtocol>()
        where TProtocol : class, IProtocol
    {
        WebSocketBindingBuilder builder = new(this);

        _state.WebSocketBindings.Add(new WebSocketProtocolBinding(
            typeof(TProtocol),
            dispatch => builder.Factory is not null
                ? builder.Factory(dispatch)
                : this.CreateProtocol<TProtocol>(dispatch),
            Port: null,
            Path: null,
            BindingBuilder: builder));

        return builder;
    }

    /// <inheritdoc />
    public NetworkApplication Build()
    {
        ServiceRegistrar.RegisterPacketRegistry();

        // Apply options eagerly so that EnsureSessionServiceRegistered
        // can read SessionStoreOptions.Enabled before handler factories
        // are captured in the dispatch closure.
        ApplyOptions(_state);

        if (_state.SessionsEnabled)
        {
            ServiceRegistrar.RegisterSessions();
        }

        IPacketDispatch DispatchFactory() => CreatePacketDispatch(_state);

        List<Func<IPacketDispatch, ListenerBinding>> serverFactories = [];

        foreach (TcpProtocolBinding registration in _state.TcpBindings)
        {
            serverFactories.Add(dispatch =>
            {
                IConnectionHub hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>()
                    ?? throw new InvalidOperationException("IConnectionHub is not registered. Call UseConnectionHub or ensure Build() is invoked.");

                IConnectionGuard guard = InstanceManager.Instance.GetExistingInstance<IConnectionGuard>()
                    ?? throw new InvalidOperationException("IConnectionGuard is not registered.");

                return BindProtocol(registration.Factory(dispatch), registration.ProtocolType, NetworkTransport.TCP, protocol =>
                {
                    ushort? port = registration.Port;

                    if (registration.BindingBuilder is ProtocolBindingBuilder tcpBuilder)
                    {
                        port = tcpBuilder.Port ?? port;
                    }

                    return port.HasValue
                        ? new TcpServerListener(port.Value, protocol, hub, guard)
                        : new TcpServerListener(protocol, hub, guard);
                });
            });
        }

        foreach (WebSocketProtocolBinding registration in _state.WebSocketBindings)
        {
            serverFactories.Add(dispatch =>
            {
                IConnectionHub hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>()
                    ?? throw new InvalidOperationException("IConnectionHub is not registered. Call UseConnectionHub or ensure Build() is invoked.");

                IConnectionGuard guard = InstanceManager.Instance.GetExistingInstance<IConnectionGuard>()
                    ?? throw new InvalidOperationException("IConnectionGuard is not registered.");

                return BindProtocol(registration.Factory(dispatch), registration.ProtocolType, NetworkTransport.WEBSOCKET, protocol =>
                {
                    ushort? port = registration.Port;
                    string? path = registration.Path;
                    WebSocketBindingBuilder? wsBuilder = registration.BindingBuilder as WebSocketBindingBuilder;

                    if (wsBuilder is not null)
                    {
                        port = wsBuilder.Port ?? port;
                        path = wsBuilder.Path ?? path;
                    }

                    WebSocketServerListener listener;
                    if (port.HasValue || path is not null)
                    {
                        NetworkWebSocketOptions wsOpt = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
                        listener = new(port ?? wsOpt.Port, path ?? wsOpt.Path, protocol, hub, guard);
                    }
                    else
                    {
                        listener = new(protocol, hub, guard);
                    }

                    if (wsBuilder is not null)
                    {
                        for (int i = 0; i < wsBuilder.HttpRoutes.Count; i++)
                        {
                            HttpRouteRegistration route = wsBuilder.HttpRoutes[i];
                            if (route.Method == HttpMethodType.Post)
                            {
                                listener.MapPost(route.Path, route.Handler);
                            }
                            else
                            {
                                listener.MapGet(route.Path, route.Handler);
                            }
                        }
                    }

                    return listener;
                });
            });
        }

        foreach (DatagramProtocolBinding registration in _state.DatagramBindings)
        {
            serverFactories.Add(dispatch =>
            {
                IConnectionHub hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>()
                    ?? throw new InvalidOperationException("IConnectionHub is not registered. Call UseConnectionHub or ensure Build() is invoked.");

                IConnectionGuard guard = InstanceManager.Instance.GetExistingInstance<IConnectionGuard>()
                    ?? throw new InvalidOperationException("IConnectionGuard is not registered.");

                return BindProtocol(registration.Factory(dispatch), registration.ProtocolType, NetworkTransport.DATAGRAM, protocol =>
                {
                    DatagramListener listener = new(
                        registration.BindingBuilder.Port ?? 0, protocol, hub, ChaCha20Poly1305DatagramProtectionFactory.Instance, guard);

                    // The ticket handler finds the listener through the instance manager.
                    InstanceManager.Instance.Register<IDatagramTicketIssuer>(listener);

                    return listener;
                });
            });
        }

        foreach (Func<IListener> factory in _state.CustomListeners)
        {
            serverFactories.Add(_ => new ListenerBinding(factory(), protocol: null, protocolType: null, transport: null));
        }

        return new NetworkApplication(_state.Logger, PrepareCallbacks, DispatchFactory, serverFactories);

        void PrepareCallbacks()
        {
            // Options were applied above; this re-applies only those reloaded since.
            ApplyOptions(_state);

            ServiceRegistrar.RegisterLogger(_state);
            ServiceRegistrar.RegisterConnectionHub(_state);

            // UseSessions()/UseGroups() run before the default hub exists, so their observers are wired here.
            ServiceRegistrar.WireSessionPersistenceObserver();
            ServiceRegistrar.WireGroupMembershipObserver();

            ServiceRegistrar.RegisterConnectionGuard(_state);
            ServiceRegistrar.RegisterBufferPoolManager(_state);
            ServiceRegistrar.RegisterObjectPoolManager(_state);

            IBufferPoolManager? bufferManager = InstanceManager.Instance.GetExistingInstance<IBufferPoolManager>();
            if (bufferManager is not null)
            {
                BufferLease.ByteArrayPool.Configure(bufferManager);
            }

            IObjectPoolManager? objectManager = InstanceManager.Instance.GetExistingInstance<IObjectPoolManager>();

            if (objectManager is ObjectPoolManager concreteManager)
            {
                BufferLease.Configure(concreteManager);
                PacketRegistry.Configure(concreteManager);
                ObjectPoolManager.Configure(concreteManager);
            }
        }
    }

    #endregion APIs

    #region Factory Methods

    /// <summary>
    /// Creates a protocol instance using the most appropriate constructor.
    /// If the protocol type has a constructor accepting <see cref="IPacketDispatch"/> (and optionally <see cref="ILogger"/>),
    /// the provided dispatch instance is injected. Otherwise, the parameterless constructor is used.
    /// </summary>
    /// <typeparam name="TProtocol">The protocol type to instantiate.</typeparam>
    /// <param name="dispatch">The packet dispatch instance to inject if the protocol supports it.</param>
    /// <returns>A new protocol instance.</returns>
    private IProtocol CreateProtocol<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProtocol>(
        IPacketDispatch dispatch)
        where TProtocol : class, IProtocol
    {
        ArgumentNullException.ThrowIfNull(dispatch);

        Type protocolType = typeof(TProtocol);

        // 1. Check for constructor taking (ILogger, IPacketDispatch) - used by DefaultProtocol
        ConstructorInfo? loggerAndDispatchCtor = protocolType.GetConstructor([typeof(ILogger), typeof(IPacketDispatch)]);
        if (loggerAndDispatchCtor is not null)
        {
            return (IProtocol)InstanceManager.Instance.CreateInstance(protocolType, _state.Logger, dispatch);
        }

        // 1.1. Check for constructor taking (IPacketDispatch, ILogger) - in case some protocol defines the parameters in this order
        ConstructorInfo? dispatchAndLoggerCtor = protocolType.GetConstructor([typeof(IPacketDispatch), typeof(ILogger)]);
        if (dispatchAndLoggerCtor is not null)
        {
            return (IProtocol)InstanceManager.Instance.CreateInstance(protocolType, dispatch, _state.Logger);
        }

        // 2. Check for constructor taking (IPacketDispatch)
        ConstructorInfo? dispatchCtor = protocolType.GetConstructor([typeof(IPacketDispatch)]);
        if (dispatchCtor is not null)
        {
            return (IProtocol)InstanceManager.Instance.CreateInstance(protocolType, dispatch);
        }

        // 3. Fallback to parameterless (or let the source-generator activator handle/throw)
        return (IProtocol)InstanceManager.Instance.CreateInstance(protocolType);
    }

    /// <summary>
    /// Creates the listener for a freshly created protocol. The protocol is not yet in the application's list, so
    /// when the listener cannot be created (for example, invalid socket options) it is disposed here instead of leaking.
    /// </summary>
    private static ListenerBinding BindProtocol(
        IProtocol protocol, Type protocolType, NetworkTransport transport, Func<IProtocol, IListener> createListener)
    {
        try
        {
            return new ListenerBinding(createListener(protocol), protocol, protocolType, transport);
        }
        catch
        {
            protocol.Dispose();
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "HandlerDescriptor.HandlerType carries DynamicallyAccessedMembers(PublicMethods) on its record parameter. " +
            "The trimmer cannot always propagate DAM through record property getters.")]
    private static IPacketDispatch CreatePacketDispatch(HostingBuilderContext state)
    {
        ArgumentNullException.ThrowIfNull(state);

        void ConfigureOptions(PacketDispatchOptions<IPacket> dispatchOptions)
        {
            for (int i = 0; i < state.PacketDispatchOptionsConfigurators.Count; i++)
            {
                state.PacketDispatchOptionsConfigurators[i](dispatchOptions);
            }

            foreach (HandlerDescriptor registration in ResolveHandlerRegistrations(state))
            {
                // IL2072: HandlerDescriptor.HandlerType carries DAM(PublicMethods) on its record
                // parameter, but the trimmer cannot always propagate the annotation through
                // record property getters. The annotation is correct and the type is preserved.
                ServiceRegistrar.RegisterHandler(dispatchOptions, registration.HandlerType, registration.Factory);
            }
        }

        if (state.CustomDispatchFactory != null)
        {
            return state.CustomDispatchFactory(ConfigureOptions);
        }

        return new PacketDispatchChannel(ConfigureOptions);
    }

    // AOT-safe: assembly scanning (Assembly.GetTypes) has been removed.
    // Handlers are registered explicitly via MapHandlers<T>() / MapHandlers(Type)
    // or discovered at compile time via source-generated PacketHandlerRegistry.
    /// <summary>
    /// Stores a handler mapping. Mapping a type that is already mapped replaces its descriptor, matching
    /// <see cref="ValidateHandlerRegistration"/>, which validates the new mapping in place of the old one;
    /// keeping both would register every opcode of the type twice when the dispatcher is built.
    /// </summary>
    private void AddOrReplaceHandler(HandlerDescriptor descriptor)
    {
        for (int i = 0; i < _state.Handlers.Count; i++)
        {
            if (_state.Handlers[i].HandlerType == descriptor.HandlerType)
            {
                _state.Handlers[i] = descriptor;
                return;
            }
        }

        _state.Handlers.Add(descriptor);
    }

    internal bool IsHandlerMapped(Type handlerType)
    {
        for (int i = 0; i < _state.Handlers.Count; i++)
        {
            if (_state.Handlers[i].HandlerType == handlerType)
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<HandlerDescriptor> ResolveHandlerRegistrations(HostingBuilderContext state) => state.Handlers;

    private void ValidateHandlerRegistration([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type handlerType, Func<object> factory)
    {
        ServiceRegistrar.RegisterObjectPoolManager(_state);

        PacketDispatchOptions<IPacket> validationOptions = new();

        for (int i = 0; i < _state.Handlers.Count; i++)
        {
            HandlerDescriptor existing = _state.Handlers[i];
            if (existing.HandlerType == handlerType)
            {
                continue;
            }

            ServiceRegistrar.RegisterHandler(validationOptions, existing.HandlerType, existing.Factory);
        }

        ServiceRegistrar.RegisterHandler(validationOptions, handlerType, factory);
    }

    private static void ApplyOptions(HostingBuilderContext state)
    {
        for (int i = 0; i < state.Options.Count; i++)
        {
            state.Options[i].Apply();
        }

        // Validate only once every callback has run: several Configure<TOptions> calls for the same type can be
        // valid together (one raises a maximum, another a minimum) while the state between them is not.
        for (int i = 0; i < state.Options.Count; i++)
        {
            state.Options[i].Validate();
        }
    }

    #endregion Factory Methods

    #region Obsolete APIs

    /// <inheritdoc />
    [Obsolete("Use MapTcp<TProtocol>() instead. This method will be removed in a future version.")]
    public IProtocolBindingBuilder ListenTcp<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProtocol>()
        where TProtocol : class, IProtocol => this.MapTcp<TProtocol>();

    /// <inheritdoc />
    [Obsolete("Use MapWebSocket<TProtocol>() instead. This method will be removed in a future version.")]
    public IWebSocketBindingBuilder ListenWebSocket<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProtocol>()
        where TProtocol : class, IProtocol => this.MapWebSocket<TProtocol>();

    #endregion Obsolete APIs
}
