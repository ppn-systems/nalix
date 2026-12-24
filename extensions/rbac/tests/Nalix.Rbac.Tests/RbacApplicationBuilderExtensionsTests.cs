// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Security;
using Nalix.Environment.Configuration;
using Nalix.Environment.IO;
using Nalix.Framework.Injection;
using Nalix.Hosting;
using Nalix.Rbac.Options;

namespace Nalix.Rbac.Tests;

[Collection(TestCollections.RbacConfiguration)]
public sealed class RbacApplicationBuilderExtensionsTests : IDisposable
{
    private readonly string _previousConfigPath;
    private readonly string _tempIniPath;

    public RbacApplicationBuilderExtensionsTests()
    {
        _previousConfigPath = ConfigurationManager.Instance.ConfigFilePath;
        _ = Directory.CreateDirectory(Directories.ConfigurationDirectory);
        _tempIniPath = Path.Combine(Directories.ConfigurationDirectory, $"rbac-ext-{Guid.NewGuid():N}.ini");
    }

    public void Dispose()
    {
        _ = ConfigurationManager.Instance.Remove<RbacOptions>();
        _ = InstanceManager.Instance.RemoveInstance(typeof(RbacOptions));
        _ = InstanceManager.Instance.RemoveInstance(typeof(RbacService));
        _ = InstanceManager.Instance.RemoveInstance(typeof(IRbacService));
        ConfigurationManager.Instance.SetConfigFilePath(_previousConfigPath, autoReload: false);
        if (File.Exists(_tempIniPath))
        {
            File.Delete(_tempIniPath);
        }
    }

    [Fact]
    public async Task UseRbac_WhenActivated_RegistersServiceAndGeneratesReport()
    {
        File.WriteAllText(_tempIniPath, """
            [Rbac]
            Roles = viewer:level=OBSERVER,priority=10,grants=metrics.read; admin:level=OWNER,priority=255,inherits=viewer,grants=*
            Bindings = ops@co.vn=admin
            """);

        ConfigurationManager.Instance.SetConfigFilePath(_tempIniPath, autoReload: false);

        using NetworkApplication app = NetworkApplication.CreateBuilder()
            .UseRbac()
            .UseRbac()
            .Build();

        await app.ActivateAsync();
        try
        {
            Assert.NotNull(InstanceManager.Instance.GetExistingInstance<IRbacService>());

            IListener listener = GetRbacListener(app);
            string report = listener.GenerateReport();
            Assert.Contains("roles=2", report, StringComparison.Ordinal);
            Assert.Contains("bindings=1", report, StringComparison.Ordinal);

            ArrayBufferWriter<byte> buffer = new();
            using (Utf8JsonWriter writer = new(buffer))
            {
                listener.WriteReportData(writer);
            }

            string json = Encoding.UTF8.GetString(buffer.WrittenSpan);
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.True(doc.RootElement.GetProperty("initialized").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("roles").GetInt32());
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    private static IListener GetRbacListener(NetworkApplication app)
    {
        FieldInfo? field = typeof(NetworkApplication).GetField("_listeners", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        IReadOnlyList<IListener>? listeners = field.GetValue(app) as IReadOnlyList<IListener>;
        Assert.NotNull(listeners);

        IListener? match = listeners.FirstOrDefault(static l => l.GetType().Name == "RbacLifecycleListener");
        Assert.NotNull(match);
        return match;
    }
}
