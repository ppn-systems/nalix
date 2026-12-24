// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Rbac.Handlers;
using Nalix.Rbac.Middleware;
using Nalix.Rbac.Options;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac;

/// <summary>
/// Provides extension methods to register <see cref="Nalix.Rbac"/> on <see cref="INetworkApplicationBuilder"/>.
/// </summary>
public static class RbacApplicationBuilderExtensions
{
    private static readonly ConditionalWeakTable<INetworkApplicationBuilder, Lazy<RbacService>> s_registrations = new();

    /// <summary>
    /// Registers the RBAC engine, inbound <see cref="RbacMiddleware"/>, and optional <c>RBAC_SYNC</c> endpoint
    /// using <see cref="RbacOptions"/> bound from Nalix's standard INI configuration (<c>[Rbac]</c> section)
    /// and any <c>Configure&lt;RbacOptions&gt;</c> delegates. Calling this method multiple times on the same builder is idempotent.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseRbac(this INetworkApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (s_registrations.TryGetValue(builder, out _))
        {
            return builder;
        }

        // Defer reading ConfigurationManager until Build() so Configure<RbacOptions>() works in any call order.
        Lazy<RbacService> lazyService = new(static () =>
        {
            RbacOptions options = ConfigurationManager.Instance.Get<RbacOptions>();
            options.Validate();

            RbacService service = new(options);
            InstanceManager.Instance.Register(options);
            InstanceManager.Instance.Register(service);
            InstanceManager.Instance.Register<IRbacService>(service);
            return service;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        s_registrations.Add(builder, lazyService);

        _ = builder.AddListener(() => new RbacLifecycleListener(lazyService));
        _ = builder.ConfigureDispatchOptions(dispatchOptions =>
        {
            RbacService service = lazyService.Value;
            RbacOptions options = ConfigurationManager.Instance.Get<RbacOptions>();
            _ = dispatchOptions.WithMiddleware(new RbacMiddleware(service, options.DenyDirectiveCooldownMs));

            if (options.EnableSyncEndpoint)
            {
                _ = dispatchOptions.WithHandler(() => new RbacSyncHandlers(service));
            }
        });

        return builder;
    }

    /// <summary>
    /// Registers the RBAC engine with an inline <see cref="RbacOptions"/> configuration callback.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configure">Configures roles, bindings, fallback roles, and resolvers.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseRbac(this INetworkApplicationBuilder builder, Action<RbacOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        return builder.Configure(configure).UseRbac();
    }

    private sealed class RbacLifecycleListener(Lazy<RbacService> lazyService) : IListener
    {
        public void Activate(CancellationToken cancellationToken = default) => _ = lazyService.Value;

        public void Deactivate(CancellationToken cancellationToken = default)
        {
        }

        public void Dispose()
        {
        }

        public string GenerateReport()
        {
            if (!lazyService.IsValueCreated)
            {
                return "Rbac: uninitialized";
            }

            RbacService service = lazyService.Value;
            RbacCatalog catalog = service.CurrentCatalog;
            return string.Format(
                CultureInfo.InvariantCulture,
                "Rbac: roles={0}, bindings={1}, fallback={2}, catalogEpoch={3}, revocations={4}",
                catalog.Roles.Count,
                service.ActiveBindingCount,
                catalog.FallbackRoles.Length,
                catalog.CatalogEpoch,
                service.RevokedSubjectCount);
        }

        public void WriteReportData(Utf8JsonWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);

            writer.WriteStartObject();
            if (!lazyService.IsValueCreated)
            {
                writer.WriteBoolean("initialized", false);
                writer.WriteEndObject();
                return;
            }

            RbacService service = lazyService.Value;
            RbacCatalog catalog = service.CurrentCatalog;
            writer.WriteBoolean("initialized", true);
            writer.WriteNumber("roles", catalog.Roles.Count);
            writer.WriteNumber("bindings", service.ActiveBindingCount);
            writer.WriteNumber("fallbackRoles", catalog.FallbackRoles.Length);
            writer.WriteNumber("catalogEpoch", catalog.CatalogEpoch);
            writer.WriteNumber("revocations", service.RevokedSubjectCount);
            writer.WriteEndObject();
        }
    }
}
