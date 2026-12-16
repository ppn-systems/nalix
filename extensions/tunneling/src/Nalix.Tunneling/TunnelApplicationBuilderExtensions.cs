// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Tunneling.Handlers;

namespace Nalix.Tunneling;

/// <summary>
/// Provides extension methods for <see cref="INetworkApplicationBuilder"/> to configure the Tunneling module.
/// </summary>
public static class TunnelApplicationBuilderExtensions
{
    /// <summary>
    /// Registers the Tunneling module into the Nalix networking pipeline.
    /// </summary>
    /// <param name="builder">The network application builder.</param>
    /// <returns>The builder for chaining.</returns>
    public static INetworkApplicationBuilder UseTunneling(this INetworkApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Initialize and register Registries
        TunnelOptions options = ConfigurationManager.Instance.Get<TunnelOptions>();
        InstanceManager.Instance.Register(options);

        ProviderRegistry providerRegistry = new();
        TunnelRegistry tunnelRegistry = new();
        TunnelSessionRegistry sessionRegistry = new();

        InstanceManager.Instance.Register(tunnelRegistry);
        InstanceManager.Instance.Register(sessionRegistry);
        InstanceManager.Instance.Register(providerRegistry);

        // Register the Tunneling handlers into the Dispatch Options. The handlers take the registries above through their
        // constructors and have no generated activator, so WithHandler<T>() cannot create them; they are created here,
        // bound to the same registries. This callback runs when the host builds the dispatch at activation, after it has
        // registered its logger, so the logger is resolved here rather than when UseTunneling is called.
        _ = builder.ConfigureDispatchOptions(dispatchOptions =>
        {
            ILogger? logger = InstanceManager.Instance.GetExistingInstance<ILogger>();

            _ = dispatchOptions.WithHandler(() => new ProviderHandler(providerRegistry, logger));
            _ = dispatchOptions.WithHandler(() => new ConsumerHandler(providerRegistry, tunnelRegistry, sessionRegistry, options, logger ?? NullLogger.Instance));
            _ = dispatchOptions.WithHandler(() => new DataConnectionHandler(tunnelRegistry, logger ?? NullLogger.Instance));
        });

        return builder;
    }
}
