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
using Nalix.Hosting;

namespace Nalix.Identity.Tests;

[Collection(TestCollections.IdentityConfiguration)]
public sealed class IdentityApplicationBuilderExtensionsTests : IDisposable
{
    private readonly string _previousConfigPath;
    private readonly string _tempIniPath;

    public IdentityApplicationBuilderExtensionsTests()
    {
        _previousConfigPath = ConfigurationManager.Instance.ConfigFilePath;
        _ = Directory.CreateDirectory(Directories.ConfigurationDirectory);
        _tempIniPath = Path.Combine(
            Directories.ConfigurationDirectory,
            $"identity-ext-test-{Guid.NewGuid():N}.ini");
    }

    public void Dispose()
    {
        _ = ConfigurationManager.Instance.Remove<IdentityOptions>();
        ConfigurationManager.Instance.SetConfigFilePath(_previousConfigPath, autoReload: false);
        if (File.Exists(_tempIniPath))
        {
            File.Delete(_tempIniPath);
        }
    }

    [Fact]
    public void UseIdentity_WhenBuiltAndDisposed_InitializesOwnedHttpClientAndReportsState()
    {
        File.WriteAllText(_tempIniPath, """
            [Identity]
            GoogleClientId = g-client
            MicrosoftClientId = m-client
            GitHubClientId = gh-client
            AppleClientId = a-client
            CustomOidcIssuer = https://sso.example.com
            CustomOidcJwksUri = https://sso.example.com/certs
            CustomOidcClientId = c-client
            AccessBindings = admin@example.com=OBSERVER; @example.com=USER
            FallbackLevel = NONE
            """);
        ConfigurationManager.Instance.SetConfigFilePath(_tempIniPath, autoReload: false);

        List<Func<IListener>> capturedListeners = [];
        INetworkApplicationBuilder builder = NetworkApplication.CreateBuilder()
            .UseIdentity();

        using NetworkApplication app = builder.Build();
        Type? extType = typeof(IdentityApplicationBuilderExtensions);
        FieldInfo? regField = extType.GetField("s_registrations", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(regField);

        IListener listener = CREATE_LISTENER_VIA_BUILDER(builder);
        using (listener)
        {
            listener.Activate();

            string beforeInitReport = listener.GenerateReport();
            Assert.Equal("Identity: uninitialized", beforeInitReport);
            Assert.Contains("\"initialized\":false", WRITE_JSON_REPORT(listener), StringComparison.Ordinal);

            // Force lazy initialization by invoking the dispatch handler factory indirectly through a second listener
            // or reading the registered lazy value via reflection.
            object? table = regField.GetValue(null);
            MethodInfo? tryGetValue = table?.GetType().GetMethod("TryGetValue");
            object?[] args = [builder, null];
            bool found = (bool)(tryGetValue?.Invoke(table, args) ?? false);
            Assert.True(found);

            object? lazyObj = args[1];
            PropertyInfo? valueProp = lazyObj?.GetType().GetProperty("Value");
            _ = valueProp?.GetValue(lazyObj);

            string afterInitReport = listener.GenerateReport();
            Assert.Contains("emails=1", afterInitReport, StringComparison.Ordinal);
            Assert.Contains("domains=1", afterInitReport, StringComparison.Ordinal);
            Assert.Contains("google=True", afterInitReport, StringComparison.Ordinal);
            Assert.Contains("apple=True", afterInitReport, StringComparison.Ordinal);
            Assert.Contains("customOidc=True", afterInitReport, StringComparison.Ordinal);

            string jsonReport = WRITE_JSON_REPORT(listener);
            Assert.Contains("\"initialized\":true", jsonReport, StringComparison.Ordinal);
            Assert.Contains("\"googleEnabled\":true", jsonReport, StringComparison.Ordinal);
            Assert.Contains("\"microsoftEnabled\":true", jsonReport, StringComparison.Ordinal);
            Assert.Contains("\"githubEnabled\":true", jsonReport, StringComparison.Ordinal);
            Assert.Contains("\"appleEnabled\":true", jsonReport, StringComparison.Ordinal);
            Assert.Contains("\"customOidcEnabled\":true", jsonReport, StringComparison.Ordinal);

            listener.Deactivate();
        }
    }

    private static IListener CREATE_LISTENER_VIA_BUILDER(INetworkApplicationBuilder builder)
    {
        Type? nestedListenerType = typeof(IdentityApplicationBuilderExtensions).GetNestedType(
            "IdentityLifecycleListener",
            BindingFlags.NonPublic);
        Assert.NotNull(nestedListenerType);

        FieldInfo? regField = typeof(IdentityApplicationBuilderExtensions).GetField(
            "s_registrations",
            BindingFlags.NonPublic | BindingFlags.Static);
        object? table = regField!.GetValue(null);
        MethodInfo? tryGetValue = table!.GetType().GetMethod("TryGetValue");
        object?[] args = [builder, null];
        _ = tryGetValue!.Invoke(table, args);

        return (IListener)Activator.CreateInstance(nestedListenerType, args[1])!;
    }

    private static string WRITE_JSON_REPORT(IListener listener)
    {
        ArrayBufferWriter<byte> buffer = new(256);
        using (Utf8JsonWriter writer = new(buffer))
        {
            listener.WriteReportData(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
