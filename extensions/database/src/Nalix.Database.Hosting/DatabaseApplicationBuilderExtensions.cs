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
        private readonly IDisposable? _context = context;
        private readonly Action? _unregisterContext = unregisterContext;
        private int _disposed;

        public DatabaseDataSource DataSource { get; } = dataSource;
        public DatabasePartition Partition { get; } = partition;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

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

    private sealed class DatabaseHostRegistration
    {
        private readonly Lock _gate = new();
        private readonly List<Action<DatabaseOptions>> _optionsConfigurators = [];
        private Func<DatabaseHostRegistration, HostedDatabaseRuntime>? _runtimeFactory;
        private HostedDatabaseRuntime? _runtime;
        private bool _listenerAdded;

        public void AddOptionsConfigurator(Action<DatabaseOptions> configure)
        {
            lock (_gate)
            {
                _optionsConfigurators.Add(configure);
            }
        }

        public bool TrySetRuntimeFactory(Func<DatabaseHostRegistration, HostedDatabaseRuntime> factory)
        {
            lock (_gate)
            {
                if (_runtimeFactory is not null)
                {
                    return false;
                }

                _runtimeFactory = factory;
                return true;
            }
        }

        public void EnsureListener(INetworkApplicationBuilder builder)
        {
            lock (_gate)
            {
                if (_listenerAdded)
                {
                    return;
                }

                _listenerAdded = true;
            }

            _ = builder.AddListener(() => new DatabaseLifecycleListener(this));
        }

        public void ApplyOptionsConfigurators(DatabaseHostBuilder hostBuilder)
        {
            lock (_gate)
            {
                for (int i = 0; i < _optionsConfigurators.Count; i++)
                {
                    _ = hostBuilder.DataSourceBuilder.Configure(_optionsConfigurators[i]);
                }
            }
        }

        public HostedDatabaseRuntime GetOrCreateRuntime()
        {
            lock (_gate)
            {
                if (_runtime is { IsDisposed: false } existing)
                {
                    return existing;
                }

                Func<DatabaseHostRegistration, HostedDatabaseRuntime> factory = _runtimeFactory ?? CreateDefaultRuntime;
                _runtime = factory(this);
                return _runtime;
            }
        }

        public HostedDatabaseRuntime? CurrentRuntime
        {
            get
            {
                lock (_gate)
                {
                    return _runtime is { IsDisposed: false } rt ? rt : null;
                }
            }
        }

        public void DisposeRuntime()
        {
            HostedDatabaseRuntime? rt;
            lock (_gate)
            {
                rt = _runtime;
                _runtime = null;
            }

            rt?.Dispose();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "Ownership transfers to HostedDatabaseRuntime; disposed in finally on exception.")]
        private static HostedDatabaseRuntime CreateDefaultRuntime(DatabaseHostRegistration registration)
        {
            DatabaseHostBuilder hostBuilder = new();
            ApplyIniFallbackDefaults(hostBuilder);
            registration.ApplyOptionsConfigurators(hostBuilder);
            DatabaseDataSource? dataSource = null;
            DatabasePartition? partition = null;

            try
            {
                dataSource = hostBuilder.DataSourceBuilder.Build();
                TaskManager taskManager = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();
                partition = new(dataSource, taskManager);
                RegisterCoreServices(dataSource, partition);
                HostedDatabaseRuntime runtime = new(dataSource, partition);
                partition = null;
                dataSource = null;
                return runtime;
            }
            finally
            {
                partition?.Dispose();
                dataSource?.Dispose();
            }
        }
    }

    private static readonly ConditionalWeakTable<INetworkApplicationBuilder, DatabaseHostRegistration> s_registrations = new();

    /// <summary>
    /// Registers the database engine and <see cref="DatabasePartition"/> lifecycle listener using <see cref="DatabaseOptions"/>
    /// bound from Nalix's standard INI configuration and any <c>Configure&lt;DatabaseOptions&gt;</c> delegates.
    /// Calling this method multiple times on the same builder is idempotent.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <returns>The builder instance for chaining.</returns>
    public static INetworkApplicationBuilder UseDatabase(this INetworkApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        DatabaseHostRegistration registration = s_registrations.GetOrCreateValue(builder);
        registration.EnsureListener(builder);
        return builder;
    }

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

        _ = builder.Configure(configure);
        DatabaseHostRegistration registration = s_registrations.GetOrCreateValue(builder);
        registration.AddOptionsConfigurator(configure);
        registration.EnsureListener(builder);
        return builder;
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

        DatabaseHostRegistration registration = s_registrations.GetOrCreateValue(builder);
        bool added = registration.TrySetRuntimeFactory(reg =>
        {
            DatabaseHostBuilder hostBuilder = new();
            TContext.ConfigureTables(hostBuilder.DataSourceBuilder);
            ApplyIniFallbackDefaults(hostBuilder);
            reg.ApplyOptionsConfigurators(hostBuilder);
            configureHost?.Invoke(hostBuilder);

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

        if (added)
        {
            registration.EnsureListener(builder);
        }

        return builder;
    }

    private static void ApplyIniFallbackDefaults(DatabaseHostBuilder hostBuilder)
    {
        DatabaseOptions iniOptions = ConfigurationManager.Instance.Get<DatabaseOptions>();
        iniOptions.Validate();
        _ = hostBuilder.DataSourceBuilder.ApplyFallbackDefaults(iniOptions);
    }

    private static void RegisterCoreServices(DatabaseDataSource dataSource, DatabasePartition partition)
    {
        InstanceManager.Instance.Register(dataSource.Options);
        InstanceManager.Instance.Register(dataSource);
        InstanceManager.Instance.Register(partition);

        ReportRegistry.Instance.Register(DatabaseReportKey.DataSource, dataSource);
        ReportRegistry.Instance.Register(DatabaseReportKey.Partition, partition);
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

        DatabaseHostRegistration registration = s_registrations.GetOrCreateValue(builder);
        bool added = registration.TrySetRuntimeFactory(reg =>
        {
            DatabaseHostBuilder hostBuilder = new();
            ApplyIniFallbackDefaults(hostBuilder);
            reg.ApplyOptionsConfigurators(hostBuilder);
            configureHost(hostBuilder);

            DatabaseDataSource? dataSource = null;
            DatabasePartition? partition = null;

            try
            {
                dataSource = hostBuilder.DataSourceBuilder.Build();
                TaskManager taskManager = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();
                partition = new(dataSource, taskManager);
                RegisterCoreServices(dataSource, partition);
                HostedDatabaseRuntime runtime = new(dataSource, partition);
                partition = null;
                dataSource = null;
                return runtime;
            }
            finally
            {
                partition?.Dispose();
                dataSource?.Dispose();
            }
        });

        if (added)
        {
            registration.EnsureListener(builder);
        }

        return builder;
    }

    private sealed class DatabaseLifecycleListener(DatabaseHostRegistration registration) : IListener
    {
        public void Activate(CancellationToken cancellationToken = default)
            => _ = registration.GetOrCreateRuntime();

        public void Deactivate(CancellationToken cancellationToken = default)
            => registration.DisposeRuntime();

        public string GenerateReport()
        {
            HostedDatabaseRuntime? runtime = registration.CurrentRuntime;
            if (runtime is null)
            {
                return "Database: uninitialized";
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0} | {1}",
                runtime.DataSource.GenerateReport(),
                runtime.Partition.GenerateReport());
        }

        public void WriteReportData(Utf8JsonWriter writer)
        {
            ArgumentNullException.ThrowIfNull(writer);

            writer.WriteStartObject();
            HostedDatabaseRuntime? runtime = registration.CurrentRuntime;
            if (runtime is null)
            {
                writer.WriteBoolean("initialized", false);
                writer.WriteEndObject();
                return;
            }

            writer.WriteBoolean("initialized", true);
            writer.WritePropertyName("dataSource");
            runtime.DataSource.WriteReportData(writer);
            writer.WritePropertyName("partition");
            runtime.Partition.WriteReportData(writer);
            writer.WriteEndObject();
        }

        public void Dispose()
            => registration.DisposeRuntime();
    }
}
