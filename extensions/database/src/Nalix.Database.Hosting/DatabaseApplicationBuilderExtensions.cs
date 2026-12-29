// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Database.Hosting.Handlers;
using Nalix.Database.Hosting.Partitions;
using Nalix.Database.Hosting.Replication;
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
    private sealed class HostedDatabaseRuntime(
        DatabaseDataSource dataSource,
        PartitionWorker partitionWorker,
        ReplicationSlotManager slotManager) : IDisposable
    {
        public readonly DatabaseDataSource DataSource = dataSource;
        public readonly PartitionWorker PartitionWorker = partitionWorker;
        public readonly ReplicationSlotManager SlotManager = slotManager;

        public void Dispose()
        {
            this.SlotManager.Dispose();
            this.PartitionWorker.Dispose();
            this.DataSource.Dispose();
        }
    }

    private static readonly ConditionalWeakTable<INetworkApplicationBuilder, Lazy<HostedDatabaseRuntime>> s_registrations = new();

    /// <summary>
    /// Registers the database engine and lifecycle listener using <see cref="DatabaseOptions"/>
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
    /// <param name="configure">Configures storage page, WAL segment, and write-buffer options.</param>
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
    /// Registers the hosted database engine, partition worker, command handlers, and logical replication handlers.
    /// </summary>
    /// <param name="builder">The application builder.</param>
    /// <param name="configureHost">Configures tables, commands, procedures, and security policies.</param>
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

        Lazy<HostedDatabaseRuntime> lazyRuntime = new(() =>
        {
            DatabaseOptions iniOptions = ConfigurationManager.Instance.Get<DatabaseOptions>();
            iniOptions.Validate();

            _ = hostBuilder.DataSourceBuilder.Configure(opts =>
            {
                if (opts.PageSizeBytes == 65536 && iniOptions.PageSizeBytes != 65536)
                {
                    opts.PageSizeBytes = iniOptions.PageSizeBytes;
                }

                if (opts.MaxWalSegmentBytes == 1073741824L && iniOptions.MaxWalSegmentBytes != 1073741824L)
                {
                    opts.MaxWalSegmentBytes = iniOptions.MaxWalSegmentBytes;
                }

                if (opts.WalBufferBytes == 131072 && iniOptions.WalBufferBytes != 131072)
                {
                    opts.WalBufferBytes = iniOptions.WalBufferBytes;
                }
            });

            DatabaseDataSource dataSource = hostBuilder.DataSourceBuilder.Build();
            PartitionWorker partition = new(dataSource);
            WalCatchupBuffer catchup = new();
            ReplicationSlotManager slotManager = new(dataSource, catchup);

            InstanceManager.Instance.Register(dataSource.Options);
            InstanceManager.Instance.Register(dataSource);
            InstanceManager.Instance.Register(partition);

            return new HostedDatabaseRuntime(dataSource, partition, slotManager);
        }, LazyThreadSafetyMode.ExecutionAndPublication);

        s_registrations.Add(builder, lazyRuntime);
        _ = builder.AddListener(() => new DatabaseLifecycleListener(lazyRuntime));
        _ = builder.ConfigureDispatchOptions(dispatchOptions =>
        {
            _ = dispatchOptions.WithHandler(() =>
            {
                HostedDatabaseRuntime rt = lazyRuntime.Value;
                return new DatabaseCommandHandlers(
                    rt.PartitionWorker,
                    hostBuilder.CommandRegistry,
                    hostBuilder.MinimumPermissionLevel,
                    hostBuilder.RequireEncryption);
            });

            _ = dispatchOptions.WithHandler(() =>
            {
                HostedDatabaseRuntime rt = lazyRuntime.Value;
                return new DatabaseReplicationHandlers(
                    rt.SlotManager,
                    hostBuilder.MinimumPermissionLevel,
                    hostBuilder.RequireEncryption);
            });
        });

        return builder;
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

            DatabaseOptions options = lazyRuntime.Value.DataSource.Options;
            return string.Format(
                CultureInfo.InvariantCulture,
                "Database: pageSize={0}, maxWalSegment={1}, lsn={2}",
                options.PageSizeBytes,
                options.MaxWalSegmentBytes,
                lazyRuntime.Value.DataSource.CurrentLsn.Value);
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

            DatabaseDataSource ds = lazyRuntime.Value.DataSource;
            writer.WriteBoolean("initialized", true);
            writer.WriteNumber("pageSizeBytes", ds.Options.PageSizeBytes);
            writer.WriteNumber("maxWalSegmentBytes", ds.Options.MaxWalSegmentBytes);
            writer.WriteNumber("walBufferBytes", ds.Options.WalBufferBytes);
            writer.WriteNumber("currentLsn", ds.CurrentLsn.Value);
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
