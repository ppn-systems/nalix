// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Hosting.Tests.TestSupport;
using Nalix.Network.Options;
using Nalix.Runtime.Options;

namespace Nalix.Hosting.Tests;

/// <summary>
/// Verifies how often <see cref="INetworkApplicationBuilder.Configure{TOptions}"/> callbacks run
/// against the process-wide options instance across Build and repeated activations.
/// </summary>
[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationBuilderConfigureTests : IDisposable
{
    private readonly int _savedMaxPerIp;
    private readonly int _savedMaxPerWindow;

    public NetworkApplicationBuilderConfigureTests()
    {
        WaitForStartupConfigReload();

        TestAssemblySetup.EnsureHighLimits();
        ConnectionQuotaOptions quota = ConfigurationManager.Instance.Get<ConnectionQuotaOptions>();
        _savedMaxPerIp = quota.MaxConnectionsPerIpAddress;
        _savedMaxPerWindow = quota.MaxConnectionsPerWindow;

        InstanceManager.Instance.Clear(dispose: false);
    }

    [Fact]
    public async Task Configure_WhenActivatedRepeatedly_RunsCallbackOnce()
    {
        ConnectionQuotaOptions quota = ConfigurationManager.Instance.Get<ConnectionQuotaOptions>();
        quota.MaxConnectionsPerIpAddress = 100;
        int calls = 0;

        int port = TestUtils.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.Configure<ConnectionQuotaOptions>(o =>
        {
            calls++;
            o.MaxConnectionsPerIpAddress += 10;
        });
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);

        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        Assert.Equal(1, calls);
        Assert.Equal(110, quota.MaxConnectionsPerIpAddress);
    }

    [Fact]
    public async Task Configure_WhenOptionsReloadedBeforeActivation_ReappliesCallbackToReloadedValues()
    {
        ConnectionQuotaOptions quota = ConfigurationManager.Instance.Get<ConnectionQuotaOptions>();
        quota.MaxConnectionsPerIpAddress = 100;
        int calls = 0;

        int port = TestUtils.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.Configure<ConnectionQuotaOptions>(o =>
        {
            calls++;
            o.MaxConnectionsPerIpAddress += 10;
        });
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)port);

        await using NetworkApplication app = builder.Build();

        // A reload re-binds the same instance from the INI file and discards the callback's change.
        ConfigurationManager.Instance.ReloadAll();
        int reloaded = quota.MaxConnectionsPerIpAddress;
        quota.MaxConnectionsPerWindow = _savedMaxPerWindow;

        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        Assert.Equal(2, calls);
        Assert.Equal(reloaded + 10, quota.MaxConnectionsPerIpAddress);
    }

    [Fact]
    public void Configure_WhenCallbacksAreValidOnlyTogether_ValidatesAfterAllCallbacksRun()
    {
        DispatchOptions dispatch = ConfigurationManager.Instance.Get<DispatchOptions>();
        int savedMin = dispatch.MinBucketCount;
        int savedMax = dispatch.MaxBucketCount;
        dispatch.MinBucketCount = 256;
        dispatch.MaxBucketCount = 16384;

        try
        {
            NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();

            // Raising the minimum above the current maximum is valid once the second callback raises the maximum.
            builder.Configure<DispatchOptions>(o => o.MinBucketCount = 32768);
            builder.Configure<DispatchOptions>(o => o.MaxBucketCount = 65536);
            builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort());

            Exception? error = Record.Exception(() =>
            {
                using NetworkApplication app = builder.Build();
            });

            Assert.Null(error);
            Assert.Equal(32768, dispatch.MinBucketCount);
            Assert.Equal(65536, dispatch.MaxBucketCount);
        }
        finally
        {
            dispatch.MinBucketCount = savedMin;
            dispatch.MaxBucketCount = savedMax;
        }
    }

    [Fact]
    public void Configure_WhenValidationFails_RejectsTheSameValuesOnTheNextBuild()
    {
        int calls = 0;

        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.Configure<ConnectionQuotaOptions>(o =>
        {
            calls++;
            o.MaxConnectionsPerIpAddress = 0; // outside [1, 10000]
        });
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort());

        _ = Assert.ThrowsAny<Exception>(() => builder.Build());

        // The options still hold the invalid value, so a second Build must reject them again rather than
        // treat them as already applied and validated.
        Exception? second = Record.Exception(() =>
        {
            using NetworkApplication app = builder.Build();
        });

        Assert.NotNull(second);
        Assert.Equal(1, calls);
    }

    public void Dispose()
    {
        ConnectionQuotaOptions quota = ConfigurationManager.Instance.Get<ConnectionQuotaOptions>();
        quota.MaxConnectionsPerIpAddress = _savedMaxPerIp;
        quota.MaxConnectionsPerWindow = _savedMaxPerWindow;
        InstanceManager.Instance.Clear(dispose: false);
    }

    /// <summary>
    /// Loading Nalix.Hosting may write server.ini, and the file watcher handles that write about 300 ms later.
    /// Waits until it has, so it cannot run in the middle of a test.
    /// </summary>
    private static void WaitForStartupConfigReload()
    {
        RuntimeHelpers.RunModuleConstructor(typeof(NetworkApplication).Module.ModuleHandle);

        string path = ConfigurationManager.Instance.ConfigFilePath;
        DateTime deadline = DateTime.UtcNow + TestUtils.Timeout;

        // LastReloadTime is also set when the manager is created, before the write. Only the watcher's reload comes
        // well over 100 ms after it; the margin also covers file times that lag behind the clock.
        while (File.Exists(path)
            && ConfigurationManager.Instance.LastReloadTime < File.GetLastWriteTimeUtc(path) + TimeSpan.FromMilliseconds(100)
            && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(10);
        }
    }
}
