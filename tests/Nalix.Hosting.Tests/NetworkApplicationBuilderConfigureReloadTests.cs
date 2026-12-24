// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Environment.Configuration;
using Nalix.Environment.IO;
using Nalix.Framework.Injection;
using Nalix.Hosting.Tests.TestSupport;
using Nalix.Network.Options;
using Xunit;

namespace Nalix.Hosting.Tests;

/// <summary>
/// Verifies that <see cref="INetworkApplicationBuilder.Configure{TOptions}"/> survives the file watcher
/// handling the library's own write of a configuration file that did not exist yet.
/// </summary>
[Collection(TestCollections.RealServer)]
public sealed class NetworkApplicationBuilderConfigureReloadTests : IDisposable
{
    private readonly string _previousPath;
    private readonly string _path;

    public NetworkApplicationBuilderConfigureReloadTests()
    {
        System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(typeof(NetworkApplication).Module.ModuleHandle);
        _previousPath = ConfigurationManager.Instance.ConfigFilePath;
        _path = Path.Combine(Directories.ConfigurationDirectory, $"reload-{Guid.NewGuid():N}.ini");

        InstanceManager.Instance.Clear(dispose: false);

        // The state of a first start: the options are bound and no file exists yet.
        ConfigurationManager.Instance.SetConfigFilePath(_path);
        TestAssemblySetup.EnsureHighLimits();
    }

    public void Dispose()
    {
        ConfigurationManager.Instance.SetConfigFilePath(_previousPath);
        TestAssemblySetup.EnsureHighLimits();
        InstanceManager.Instance.Clear(dispose: false);
        File.Delete(_path);
    }

    [Fact]
    public async Task Configure_WhenOwnWriteOfMissingFileIsHandled_KeepsValueAfterActivation()
    {
        ConnectionQuotaOptions quota = ConfigurationManager.Instance.Get<ConnectionQuotaOptions>();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.Configure<ConnectionQuotaOptions>(o => o.MaxConnectionsPerIpAddress = 4321);
        builder.MapTcp<TestUtils.IntegrationTestProtocol>().OnPort((ushort)TestUtils.GetFreePort());

        await using NetworkApplication app = builder.Build();
        await app.ActivateAsync().WaitAsync(TestUtils.Timeout);

        DateTime before = ConfigurationManager.Instance.LastReloadTime;
        ConfigurationManager.Instance.Flush();
        bool handled = SpinWait.SpinUntil(() => ConfigurationManager.Instance.LastReloadTime > before, TestUtils.Timeout);
        await app.DeactivateAsync().WaitAsync(TestUtils.Timeout);

        Assert.True(handled, "The file watcher did not handle the write in time.");
        Assert.Equal(4321, quota.MaxConnectionsPerIpAddress);
    }
}
