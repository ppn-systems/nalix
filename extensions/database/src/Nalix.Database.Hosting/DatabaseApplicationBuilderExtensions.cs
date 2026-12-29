// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Database.Options;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting;

namespace Nalix.Database.Hosting;

/// <summary>
/// Provides extension methods to register <c>Nalix.Database</c> on <see cref="INetworkApplicationBuilder"/>.
/// </summary>
public static class DatabaseApplicationBuilderExtensions
{
    private static readonly ConditionalWeakTable<INetworkApplicationBuilder, Lazy<DatabaseOptions>> s_registrations = new();

    /// <summary>
    /// Registers the database engine and lifecycle listener using <see cref="DatabaseOptions"/>
    /// bound from Nalix's standard INI configuration and any <c>Configure&lt;DatabaseOptions&gt;</c> delegates.
    /// Calling this method multiple times on the same builder is idempotent.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseDatabase(this INetworkApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (s_registrations.TryGetValue(builder, out _))
        {
            return builder;
        }

        // Defer reading ConfigurationManager until Build()/Activate() so Configure<DatabaseOptions>() works in any order.
        Lazy<DatabaseOptions> lazyOptions = new(static () =>
        {
            DatabaseOptions options = ConfigurationManager.Instance.Get<DatabaseOptions>();
            options.Validate();
            InstanceManager.Instance.Register(options);
            return options;
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        s_registrations.Add(builder, lazyOptions);
        _ = builder.AddListener(() => new DatabaseLifecycleListener(lazyOptions));

        return builder;
    }

    /// <summary>
    /// Registers the database engine with an inline <see cref="DatabaseOptions"/> configuration callback.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configure">Configures storage page, commit-log segment, and write-buffer options.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseDatabase(
        this INetworkApplicationBuilder builder,
        Action<DatabaseOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        return builder.Configure(configure).UseDatabase();
    }

    private sealed class DatabaseLifecycleListener(Lazy<DatabaseOptions> lazyOptions) : IListener
    {
        public void Activate(CancellationToken cancellationToken = default)
            => _ = lazyOptions.Value;

        public void Deactivate(CancellationToken cancellationToken = default)
        {
        }

        public string GenerateReport()
        {
            if (!lazyOptions.IsValueCreated)
            {
                return "Database: uninitialized";
            }

            DatabaseOptions options = lazyOptions.Value;
            return string.Format(
                CultureInfo.InvariantCulture,
                "Database: pageSize={0}, maxWalSegment={1}",
                options.PageSizeBytes,
                options.MaxWalSegmentBytes);
        }

        public void WriteReportData(Utf8JsonWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);

            writer.WriteStartObject();
            if (!lazyOptions.IsValueCreated)
            {
                writer.WriteBoolean("initialized", false);
                writer.WriteEndObject();
                return;
            }

            DatabaseOptions options = lazyOptions.Value;
            writer.WriteBoolean("initialized", true);
            writer.WriteNumber("pageSizeBytes", options.PageSizeBytes);
            writer.WriteNumber("maxWalSegmentBytes", options.MaxWalSegmentBytes);
            writer.WriteNumber("walBufferBytes", options.WalBufferBytes);
            writer.WriteEndObject();
        }

        public void Dispose()
        {
        }
    }
}
