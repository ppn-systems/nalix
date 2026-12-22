// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Hosting.Tests.TestSupport;
using Nalix.Runtime.Handlers;

namespace Nalix.Hosting.Tests;

/// <summary>
/// <c>UseObjectPoolManager</c> accepts any <see cref="IObjectPoolManager"/>, while the framework's own pools need the
/// concrete <see cref="ObjectPoolManager.Shared"/>.
/// </summary>
/// <remarks>
/// <see cref="ObjectPoolManager.Shared"/> can be configured once per process and earlier tests have usually done it,
/// which hides a host that never configures it. Each test therefore starts from an unconfigured one, and
/// <see cref="Dispose"/> puts the previous pools back. Tests of this assembly never run in parallel.
/// </remarks>
[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationBuilderObjectPoolTests : IDisposable
{
    private static readonly FieldInfo s_sharedField =
        typeof(ObjectPoolManager).GetField("s_shared", BindingFlags.Static | BindingFlags.NonPublic)!;

    private readonly object? _previousShared = s_sharedField.GetValue(null);
    private readonly IObjectPoolManager? _previousShellPool = BufferLease.ShellPoolManager;
    private readonly IObjectPoolManager? _previousPacketPool = PacketRegistry.Manager;

    public NetworkApplicationBuilderObjectPoolTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        InstanceManager.Instance.Clear(dispose: false);
        s_sharedField.SetValue(null, null);
    }

    public void Dispose()
    {
        InstanceManager.Instance.Clear(dispose: false);
        BufferLease.Configure(_previousShellPool!);
        PacketRegistry.Configure(_previousPacketPool);

        // Types first used by a test here captured the pool it configured, so keep that one when there was none before.
        if (_previousShared is not null)
        {
            s_sharedField.SetValue(null, _previousShared);
        }
    }

    [Fact]
    public void MapHandlers_WithCustomObjectPoolManager_ConfiguresSharedPool()
    {
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseObjectPoolManager(new CountingPoolManager());

        _ = builder.MapHandlers(typeof(SystemControlHandlers));

        Assert.NotNull(ObjectPoolManager.Shared);
    }

    [Fact]
    public async Task ActivateAsync_WithCustomObjectPoolManager_UsesItWhereAnyManagerIsAccepted()
    {
        CountingPoolManager custom = new();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseObjectPoolManager(custom);
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort());

        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        BufferLease.Rent(16).Dispose();
        Control.Create().Dispose();
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        Assert.Equal((1, 1), custom.CountsOf<BufferLease>());
        Assert.Equal((1, 1), custom.CountsOf<Control>());
    }

    [Fact]
    public async Task ActivateAsync_WithCustomObjectPoolManager_RegistersItBesideTheSharedPool()
    {
        CountingPoolManager custom = new();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.UseObjectPoolManager(custom);

        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        Assert.Same(custom, InstanceManager.Instance.GetExistingInstance<IObjectPoolManager>());
        Assert.Same(ObjectPoolManager.Shared, InstanceManager.Instance.GetExistingInstance<ObjectPoolManager>());
        Assert.Same(custom, Framework.ReportRegistry.Instance.Get<IObjectPoolManager>(CoreTelemetryTarget.ObjectPools));
        Assert.False(custom.IsDisposed);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
    }

    [Fact]
    public void MapHandlers_WhenConcreteManagerIsOnlyRegistered_SharesThatManager()
    {
        // Not disposed: it stays the shared pool of the process when this test runs first.
        ObjectPoolManager registered = new();
        InstanceManager.Instance.Register<IObjectPoolManager>(registered);
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();

        _ = builder.MapHandlers(typeof(SystemControlHandlers));

        Assert.Same(registered, ObjectPoolManager.Shared);
    }

    /// <summary>An unrelated pool manager that counts rents and returns per type.</summary>
    private sealed class CountingPoolManager : IObjectPoolManager, IDisposable
    {
        private readonly ConcurrentDictionary<Type, (int Rented, int Returned)> _counts = new();

        public bool IsDisposed { get; private set; }

        public (int Rented, int Returned) CountsOf<T>() => _counts.GetValueOrDefault(typeof(T));

        public T Get<T>() where T : IPoolable, new()
        {
            _ = _counts.AddOrUpdate(typeof(T), (1, 0), static (_, c) => (c.Rented + 1, c.Returned));
            T item = new();
            (item as IPoolRentable)?.OnRent();
            return item;
        }

        public void Return<T>(T obj) where T : IPoolable
        {
            _ = _counts.AddOrUpdate(typeof(T), (0, 1), static (_, c) => (c.Rented, c.Returned + 1));
            obj.ResetForPool();
        }

        public int Prealloc<T>(int count) where T : IPoolable, new() => 0;

        public bool SetMaxCapacity<T>(int maxCapacity) where T : IPoolable => true;

        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer)
        {
        }

        public void Dispose() => this.IsDisposed = true;
    }
}
