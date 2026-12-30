// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Database.Concurrency;
using Nalix.Database.Options;
using Nalix.Environment.Configuration;
using Nalix.Framework;
using Nalix.Framework.Injection;
using Nalix.Framework.Tasks;
using Nalix.Hosting;

namespace Nalix.Database.Hosting;

/// <summary>
/// Provides extension methods to register server-side <c>Nalix.Database</c> services on <see cref="INetworkApplicationBuilder"/>
/// without exposing any default network command or replication endpoints.
/// </summary>
public static class DatabaseApplicationBuilderExtensions
{
    private sealed class HostedDatabaseRuntime(
        DatabaseDataSource dataSource,
        DatabasePartition partition,
        IDisposable? context = null,
        Action? unregisterContext = null) : IDisposable
    {
        public DatabaseDataSource DataSource { get; } = dataSource;
        public DatabasePartition Partition { get; } = partition;
        private readonly IDisposable? _context = context;
        private readonly Action? _unregisterContext = unregisterContext;

        public void Dispose()
        {
            _ = ReportRegistry.Instance.Unregister<DatabasePartition>(DatabaseReportKey.Partition);
            _ = ReportRegistry.Instance.Unregister<DatabaseDataSource>(DatabaseReportKey.DataSource);

            TryRemoveRegisteredInstance(this.Partition);
            TryRemoveRegisteredInstance(this.DataSource);
            TryRemoveRegisteredInstance(this.DataSource.Options);
            if (_unregisterContext is not null)
            {
                try
                {
                    _unregisterContext();
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            _context?.Dispose();
            this.Partition.Dispose();
            this.DataSource.Dispose();
        }

        private static void TryRemoveRegisteredInstance<T>(T expected)
            where T : class
        {
            try
            {
                if (ReferenceEquals(InstanceManager.Instance.GetExistingInstance<T>(), expected))
                {
                    _ = InstanceManager.Instance.RemoveInstance(typeof(T));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
            }
        }
    }

    private static readonly ConditionalWeakTable<INetworkApplicationBuilder, Lazy<HostedDatabaseRuntime>> s_registrations = new();

    /// <summary>
    /// Registers the database engine and <see cref="DatabasePartition"/> lifecycle listener using <see cref="DatabaseOptions"/>
    /// bound from Nalix's standard INI configuration and any <c>Configure&lt;DatabaseOptions&gt;</c> delegates.
    /// Calling this method multiple times on the same builder is idempotent.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseDatabase(this INetworkApplicationBuilder builder)
        => builder.UseDatabase(static _ => { });

    /// <summary>
    /// Registers the database engine with an inline <see cref="DatabaseOptions"/> configuration callback.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configure">Configures storage pages, WAL segments, buffering, and checkpoints.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseDatabase(
        this INetworkApplicationBuilder builder,
        Action<DatabaseOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        return builder.Configure(configure).UseDatabase();
    }

    /// <summary>
    /// Registers a strongly typed EF-style <typeparamref name="TContext"/>, automatically registering all its tables,
    /// <see cref="DatabaseDataSource"/>, <see cref="DatabasePartition"/>, and <see cref="DatabaseOptions"/> in <see cref="InstanceManager"/>.
    /// </summary>
    /// <typeparam name="TContext">The source-generated <see cref="DatabaseContext"/> type.</typeparam>
    /// <param name="builder">The application builder.</param>
    /// <param name="configureHost">Optional callback to configure storage, migrations, and options.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseDatabase<TContext>(
        this INetworkApplicationBuilder builder,
        Action<DatabaseHostBuilder>? configureHost = null)
        where TContext : DatabaseContext, IDatabaseContext<TContext>
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (s_registrations.TryGetValue(builder, out _))
        {
            return builder;
        }

        DatabaseHostBuilder hostBuilder = new();
        TContext.ConfigureTables(hostBuilder.DataSourceBuilder);
        configureHost?.Invoke(hostBuilder);

        return RegisterRuntime(builder, () =>
        {
            ApplyIniFallbackDefaults(hostBuilder);
            TaskManager taskManager = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();
            (TContext context, DatabaseDataSource dataSource, DatabasePartition partition) =
                DatabaseContext.CreateHosted<TContext>(hostBuilder.DataSourceBuilder, ds => new DatabasePartition(ds, taskManager));

            try
            {
                RegisterCoreServices(dataSource, partition);
                InstanceManager.Instance.Register(context);

                TContext capturedContext = context;
                return new HostedDatabaseRuntime(
                    dataSource,
                    partition,
                    context,
                    () =>
                    {
                        if (ReferenceEquals(InstanceManager.Instance.GetExistingInstance<TContext>(), capturedContext))
                        {
                            _ = InstanceManager.Instance.RemoveInstance(typeof(TContext));
                        }
                    });
            }
            catch
            {
                context.Dispose();
                partition.Dispose();
                dataSource.Dispose();
                throw;
            }
        });
    }

    private static void ApplyIniFallbackDefaults(DatabaseHostBuilder hostBuilder)
    {
        DatabaseOptions iniOptions = ConfigurationManager.Instance.Get<DatabaseOptions>();
        iniOptions.Validate();
        _ = hostBuilder.DataSourceBuilder.ApplyFallbackDefaults(iniOptions);
    }

    private static DatabaseDataSource BuildConfiguredDataSource(DatabaseHostBuilder hostBuilder)
    {
        ApplyIniFallbackDefaults(hostBuilder);
        return hostBuilder.DataSourceBuilder.Build();
    }

    private static void RegisterCoreServices(DatabaseDataSource dataSource, DatabasePartition partition)
    {
        InstanceManager.Instance.Register(dataSource.Options);
        InstanceManager.Instance.Register(dataSource);
        InstanceManager.Instance.Register(partition);

        ReportRegistry.Instance.Register(DatabaseReportKey.DataSource, dataSource);
        ReportRegistry.Instance.Register(DatabaseReportKey.Partition, partition);
    }

    private static INetworkApplicationBuilder RegisterRuntime(
        INetworkApplicationBuilder builder,
        Func<HostedDatabaseRuntime> factory)
    {
        Lazy<HostedDatabaseRuntime> lazyRuntime = new(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        s_registrations.Add(builder, lazyRuntime);
        _ = builder.AddListener(() => new DatabaseLifecycleListener(lazyRuntime));
        return builder;
    }

    /// <summary>
    /// Registers the hosted server-side database engine, <see cref="DatabasePartition"/>, DI registrations,
    /// and <see cref="ReportRegistry"/> diagnostics without adding any built-in network packet handlers.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configureHost">Configures tables, storage, and engine options.</param>
    /// <returns>The builder instance for chaining.</returns>
    [OverloadResolutionPriority(1)]
    public static INetworkApplicationBuilder UseDatabase(
        this INetworkApplicationBuilder builder,
        Action<DatabaseHostBuilder> configureHost)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configureHost);

        if (s_registrations.TryGetValue(builder, out _))
        {
            return builder;
        }

        DatabaseHostBuilder hostBuilder = new();
        configureHost(hostBuilder);

        return RegisterRuntime(builder, () =>
        {
            DatabaseDataSource dataSource = BuildConfiguredDataSource(hostBuilder);
            TaskManager taskManager = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();
            DatabasePartition partition = new(dataSource, taskManager);

            try
            {
                RegisterCoreServices(dataSource, partition);
                return new HostedDatabaseRuntime(dataSource, partition);
            }
            catch
            {
                partition.Dispose();
                dataSource.Dispose();
                throw;
            }
        });
    }

    private sealed class DatabaseLifecycleListener(Lazy<HostedDatabaseRuntime> lazyRuntime) : IListener
    {
        public void Activate(CancellationToken cancellationToken = default)
            => _ = lazyRuntime.Value;

        public void Deactivate(CancellationToken cancellationToken = default)
        {
            if (lazyRuntime.IsValueCreated)
            {
                lazyRuntime.Value.Dispose();
            }
        }

        public string GenerateReport()
        {
            if (!lazyRuntime.IsValueCreated)
            {
                return "Database: uninitialized";
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} | {1}",
                lazyRuntime.Value.DataSource.GenerateReport(),
                lazyRuntime.Value.Partition.GenerateReport());
        }

        public void WriteReportData(Utf8JsonWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);

            writer.WriteStartObject();
            if (!lazyRuntime.IsValueCreated)
            {
                writer.WriteBoolean("initialized", false);
                writer.WriteEndObject();
                return;
            }

            writer.WriteBoolean("initialized", true);
            writer.WritePropertyName("dataSource");
            lazyRuntime.Value.DataSource.WriteReportData(writer);
            writer.WritePropertyName("partition");
            lazyRuntime.Value.Partition.WriteReportData(writer);
            writer.WriteEndObject();
        }

        public void Dispose()
        {
            if (lazyRuntime.IsValueCreated)
            {
                lazyRuntime.Value.Dispose();
            }
        }
    }
}
