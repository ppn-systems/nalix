// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Concurrency;
using Nalix.Framework;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using NSubstitute;

namespace Nalix.Database.Hosting.Tests;

[Table("hosted_items")]
public partial struct HostedItem
{
    [Key]
    public ulong Id;
    public int Quantity;
}

[DatabaseContext]
public sealed partial class HostedTestDbContext : DatabaseContext
{
    public DatabaseTable<ulong, HostedItem> Items => this.Set<ulong, HostedItem>();
}

[Collection(TestCollections.Host)]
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
        _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

        _ = builder.UseDatabase(static host =>
        {
            _ = host.RegisterTable<ulong, HostedItem>();
        });

        Assert.NotNull(capturedFactory);
        using IListener listener = capturedFactory!();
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

    [Fact]
    public void UseDatabaseGenericContext_RegistersContextAndTablesInInstanceManager()
    {
        Func<IListener>? capturedFactory = null;
        INetworkApplicationBuilder builder = Substitute.For<INetworkApplicationBuilder>();
        _ = builder.AddListener(Arg.Do<Func<IListener>>(f => capturedFactory = f));

        _ = builder.UseDatabase<HostedTestDbContext>(static host => _ = host.UseVolatileMemory());

        Assert.NotNull(capturedFactory);
        using IListener listener = capturedFactory!();
        listener.Activate();

        HostedTestDbContext? ctx = InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>();
        Assert.NotNull(ctx);

        _ = ctx.Items.Add(new HostedItem { Id = 10UL, Quantity = 3 });
        Assert.Equal(1, ctx.Items.Count);

        listener.Deactivate();
        Assert.Null(InstanceManager.Instance.GetExistingInstance<HostedTestDbContext>());
    }
}
