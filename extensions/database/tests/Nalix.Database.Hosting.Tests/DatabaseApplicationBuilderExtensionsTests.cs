// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Database.Concurrency;
using Nalix.Database.Hosting.Tests.TestSupport;
using Nalix.Database.Options;
using Nalix.Framework;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using NSubstitute;

namespace Nalix.Database.Hosting.Tests;

[Collection(TestCollections.DatabaseHost)]
public sealed class DatabaseApplicationBuilderExtensionsTests
{
    [Fact]
    public void UseDatabase_WhenBuilderIsNull_ThrowsArgumentNullException()
    {
        INetworkApplicationBuilder? builder = null;

        _ = Assert.Throws<ArgumentNullException>(() => builder!.UseDatabase());
    }

    [Fact]
    public void UseDatabase_WhenCalledTwice_RegistersListenerOnce()
    {
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();

        _ = builder.UseDatabase();
        _ = builder.UseDatabase();

        _ = builder.Received(1).AddListener(Arg.Any<Func<IListener>>());
    }

    [Fact]
    public void UseDatabase_WhenActivatedAndDeactivated_RegistersAndCleansUpInstanceManagerAndReportRegistry()
    {
        Func<IListener>? capturedFactory = null;
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        _ = builder.Configure(Arg.Any<Action<DatabaseOptions>>()).Returns(builder);
        _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

        _ = builder.UseDatabase(static host =>
        {
            _ = host.RegisterTable<ulong, HostedItem>();
        });

        Assert.NotNull(capturedFactory);
        using IListener listener = capturedFactory!();
        try
        {
            listener.Activate();

            DatabaseDataSource? ds = InstanceManager.Instance.GetExistingInstance<DatabaseDataSource>();
            DatabasePartition? partition = InstanceManager.Instance.GetExistingInstance<DatabasePartition>();
            Assert.NotNull(ds);
            Assert.NotNull(partition);
            Assert.NotNull(ReportRegistry.Instance.Get<DatabaseDataSource>(DatabaseReportKey.DataSource));
            Assert.NotNull(ReportRegistry.Instance.Get<DatabasePartition>(DatabaseReportKey.Partition));

            _ = ds.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, HostedItem>().Insert(new HostedItem { Id = 1UL, Quantity = 5 });
            });

            Assert.Contains("rows=1", listener.GenerateReport(), StringComparison.Ordinal);

            listener.Deactivate();
            Assert.Null(ReportRegistry.Instance.Get<DatabaseDataSource>(DatabaseReportKey.DataSource));
            Assert.Null(ReportRegistry.Instance.Get<DatabasePartition>(DatabaseReportKey.Partition));
            Assert.Null(InstanceManager.Instance.GetExistingInstance<DatabaseDataSource>());
            Assert.Null(InstanceManager.Instance.GetExistingInstance<DatabasePartition>());
        }
        finally
        {
            listener.Deactivate();
        }
    }

    [Fact]
    public void UseDatabase_WithTypedContext_RegistersAndCleansUpContext()
    {
        Func<IListener>? capturedFactory = null;
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        _ = builder.Configure(Arg.Any<Action<DatabaseOptions>>()).Returns(builder);
        _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

        _ = builder.UseDatabase<HostedTestDbContext>(static host => _ = host.UseVolatileMemory());

        Assert.NotNull(capturedFactory);
        using IListener listener = capturedFactory!();
        try
        {
            listener.Activate();

            HostedTestDbContext? ctx = InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>();
            Assert.NotNull(ctx);

            _ = ctx.Items.Add(new HostedItem { Id = 10UL, Quantity = 3 });
            Assert.Equal(1, ctx.Items.Count);

            listener.Deactivate();
            Assert.Null(InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>());
        }
        finally
        {
            listener.Deactivate();
        }
    }

    [Fact]
    public void UseDatabase_WithOptionsAction_AppliesOptionsAndWritesValidJsonReports()
    {
        Func<IListener>? capturedFactory = null;
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        _ = builder.Configure(Arg.Any<Action<DatabaseOptions>>()).Returns(builder);
        _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

        _ = builder.UseDatabase(static (DatabaseOptions opts) =>
        {
            opts.SyncMode = WalSyncMode.Disabled;
            opts.PageSlotCapacity = 128;
        });

        Assert.NotNull(capturedFactory);
        using IListener listener = capturedFactory!();

        Assert.Equal("Database: uninitialized", listener.GenerateReport());
        using (MemoryStream uninitStream = new())
        {
            using (Utf8JsonWriter w = new(uninitStream))
            {
                listener.WriteReportData(w);
            }

            using JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(uninitStream.ToArray()));
            Assert.False(doc.RootElement.GetProperty("initialized").GetBoolean());
        }

        try
        {
            listener.Activate();
            using (MemoryStream initStream = new())
            {
                using (Utf8JsonWriter w = new(initStream))
                {
                    listener.WriteReportData(w);
                }

                using JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(initStream.ToArray()));
                Assert.True(doc.RootElement.GetProperty("initialized").GetBoolean());
                Assert.True(doc.RootElement.TryGetProperty("dataSource", out _));
                Assert.True(doc.RootElement.TryGetProperty("partition", out _));
            }

            listener.Deactivate();
            listener.Deactivate();
        }
        finally
        {
            listener.Deactivate();
        }
    }

    [Fact]
    public void UseDatabase_WhenOptionsPrecedeTypedContext_AppliesOptionsAndRegistersContext()
    {
        Func<IListener>? capturedFactory = null;
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        _ = builder.Configure(Arg.Any<Action<DatabaseOptions>>()).Returns(builder);
        _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

        _ = builder
            .UseDatabase(static (DatabaseOptions opts) =>
            {
                opts.SyncMode = WalSyncMode.Disabled;
                opts.PageSlotCapacity = 128;
            })
            .UseDatabase<HostedTestDbContext>();

        Assert.NotNull(capturedFactory);
        using IListener listener = capturedFactory!();
        try
        {
            listener.Activate();

            DatabaseOptions? options = InstanceManager.Instance.GetExistingInstance<DatabaseOptions>();
            HostedTestDbContext? ctx = InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>();
            Assert.NotNull(options);
            Assert.NotNull(ctx);
            Assert.Equal(WalSyncMode.Disabled, options.SyncMode);
            Assert.Equal(128, options.PageSlotCapacity);

            _ = ctx.Items.Add(new HostedItem { Id = 22UL, Quantity = 7 });
            Assert.Equal(1, ctx.Items.Count);
        }
        finally
        {
            listener.Deactivate();
        }

        Assert.Null(InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>());
        Assert.Null(InstanceManager.Instance.GetExistingInstance<DatabaseOptions>());
        Assert.Null(InstanceManager.Instance.GetExistingInstance<DatabaseDataSource>());
        Assert.Null(InstanceManager.Instance.GetExistingInstance<DatabasePartition>());
        Assert.Null(ReportRegistry.Instance.Get<DatabaseDataSource>(DatabaseReportKey.DataSource));
        Assert.Null(ReportRegistry.Instance.Get<DatabasePartition>(DatabaseReportKey.Partition));
    }

    [Fact]
    public void Activate_AfterDeactivate_RecreatesAndReregistersRuntime()
    {
        Func<IListener>? capturedFactory = null;
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        _ = builder.Configure(Arg.Any<Action<DatabaseOptions>>()).Returns(builder);
        _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

        _ = builder.UseDatabase(static host =>
        {
            _ = host.RegisterTable<ulong, HostedItem>();
        });

        Assert.NotNull(capturedFactory);
        using IListener listener = capturedFactory!();
        try
        {
            listener.Activate();

            DatabaseDataSource? firstDataSource = InstanceManager.Instance.GetExistingInstance<DatabaseDataSource>();
            DatabasePartition? firstPartition = InstanceManager.Instance.GetExistingInstance<DatabasePartition>();
            Assert.NotNull(firstDataSource);
            Assert.NotNull(firstPartition);

            listener.Deactivate();
            Assert.Null(InstanceManager.Instance.GetExistingInstance<DatabaseDataSource>());
            Assert.Null(InstanceManager.Instance.GetExistingInstance<DatabasePartition>());
            Assert.Null(ReportRegistry.Instance.Get<DatabaseDataSource>(DatabaseReportKey.DataSource));
            Assert.Null(ReportRegistry.Instance.Get<DatabasePartition>(DatabaseReportKey.Partition));

            listener.Activate();

            DatabaseDataSource? secondDataSource = InstanceManager.Instance.GetExistingInstance<DatabaseDataSource>();
            DatabasePartition? secondPartition = InstanceManager.Instance.GetExistingInstance<DatabasePartition>();
            Assert.NotNull(secondDataSource);
            Assert.NotNull(secondPartition);
            Assert.NotSame(firstDataSource, secondDataSource);
            Assert.NotSame(firstPartition, secondPartition);
            Assert.NotNull(ReportRegistry.Instance.Get<DatabaseDataSource>(DatabaseReportKey.DataSource));
            Assert.NotNull(ReportRegistry.Instance.Get<DatabasePartition>(DatabaseReportKey.Partition));

            _ = secondDataSource.ExecuteTransaction(static tx =>
            {
                _ = tx.Table<ulong, HostedItem>().Insert(new HostedItem { Id = 99UL, Quantity = 4 });
            });

            Assert.Contains("rows=1", listener.GenerateReport(), StringComparison.Ordinal);
        }
        finally
        {
            listener.Deactivate();
        }
    }
}
