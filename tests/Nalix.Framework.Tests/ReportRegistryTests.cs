// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;
using Nalix.Framework;
using Nalix.Framework.Injection;
using Xunit;

namespace Nalix.Framework.Tests;

/// <summary>
/// Verifies the correctness of the <see cref="ReportRegistry"/> class.
/// </summary>
[Collection(TestCollections.SequentialPooling)]
public sealed class ReportRegistryTests : IDisposable
{
    private readonly ReportRegistry _registry = ReportRegistry.Instance;

    public ReportRegistryTests()
    {
        _registry.Clear();
    }

    public void Dispose()
    {
        _registry.Clear();
    }

    [Fact]
    public void Get_AfterRegister_ReturnsInstanceForKeyAndType()
    {
        var fake = new FakeReportable("telemetry data");
        _registry.Register<IReportable>(NetworkTransport.TCP, fake);

        var resolved = _registry.Get<IReportable>(NetworkTransport.TCP);
        Assert.Same(fake, resolved);

        var resolvedUdp = _registry.Get<IReportable>(NetworkTransport.DATAGRAM);
        Assert.Null(resolvedUdp);
    }

    [Fact]
    public void Unregister_WhenInstanceRegistered_RemovesInstance()
    {
        var fake = new FakeReportable("telemetry data");
        _registry.Register<IReportable>(NetworkTransport.TCP, fake);

        var removed = _registry.Unregister<IReportable>(NetworkTransport.TCP);
        Assert.True(removed);

        var resolved = _registry.Get<IReportable>(NetworkTransport.TCP);
        Assert.Null(resolved);
    }

    [Fact]
    public void Clear_WhenRegistrationsExist_EmptiesAllRegistrations()
    {
        var fake1 = new FakeReportable("1");
        var fake2 = new FakeReportable("2");

        _registry.Register<IReportable>(NetworkTransport.TCP, fake1);
        _registry.Register<IReportable>(NetworkTransport.DATAGRAM, fake2);

        _registry.Clear();

        Assert.Null(_registry.Get<IReportable>(NetworkTransport.TCP));
        Assert.Null(_registry.Get<IReportable>(NetworkTransport.DATAGRAM));
    }

    [Fact]
    public void GenerateReport_WhenInstanceRegistered_FormatsTextAndJson()
    {
        var fake = new FakeReportable("metrics content");
        _registry.Register<IReportable>(NetworkTransport.TCP, fake);

        string textReport = _registry.GenerateReport();
        Assert.Contains("NetworkTransport.TCP", textReport);
        Assert.Contains(nameof(FakeReportable), textReport);

        using var ms = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            _registry.WriteReportData(writer);
        }
        string jsonReport = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("TCP", jsonReport);

        using JsonDocument doc = JsonDocument.Parse(jsonReport);
        Assert.Equal(1, doc.RootElement.GetProperty("Registrations").GetArrayLength());
    }

    [Fact]
    public void AutoIndex_WhenTaskManagerRegistered_IndexesItByTelemetryTarget()
    {
        var manager = new InstanceManager();
        var taskManager = new Nalix.Framework.Tasks.TaskManager();

        try
        {
            manager.Register<ITaskManager>(taskManager);

            var resolved = _registry.Get<ITaskManager>(CoreTelemetryTarget.Tasks);
            Assert.Same(taskManager, resolved);
        }
        finally
        {
            taskManager.Dispose();
            manager.Clear(dispose: true);
        }
    }

    [Fact]
    public void AutoIndex_WhenBufferPoolManagerRegistered_IndexesItByTelemetryTarget()
    {
        var manager = new InstanceManager();
        var bufferManager = new Nalix.Framework.Memory.Buffers.BufferPoolManager();

        try
        {
            manager.Register<Nalix.Framework.Memory.Buffers.BufferPoolManager>(bufferManager);

            var resolved = _registry.Get<IBufferPoolManager>(CoreTelemetryTarget.Buffers);
            Assert.Same(bufferManager, resolved);
        }
        finally
        {
            bufferManager.Dispose();
            manager.Clear(dispose: true);
        }
    }

    [Fact]
    public void AutoIndex_WhenObjectPoolManagerRegistered_IndexesItByTelemetryTarget()
    {
        var manager = new InstanceManager();
        var objectManager = new Nalix.Framework.Memory.Objects.ObjectPoolManager();

        try
        {
            manager.Register<Nalix.Framework.Memory.Objects.ObjectPoolManager>(objectManager);

            var resolved = _registry.Get<IObjectPoolManager>(CoreTelemetryTarget.ObjectPools);
            Assert.Same(objectManager, resolved);
        }
        finally
        {
            objectManager.Dispose();
            manager.Clear(dispose: true);
        }
    }

    [Fact]
    public void AutoIndex_WhenRateLimitersRegistered_IndexesWithoutCollision()
    {
        var manager = new InstanceManager();
        var gateMock = new ConcurrencyGate();
        var policyMock = new PolicyRateLimiter();
        var tokenMock = new TokenBucketLimiter();

        try
        {
            manager.Register<IReportable>(gateMock);
            manager.Register<IReportable>(policyMock);
            manager.Register<IReportable>(tokenMock);

            var resolvedGate = _registry.Get<IReportable>(CoreTelemetryTarget.ConcurrencyGate);
            var resolvedPolicy = _registry.Get<IReportable>(CoreTelemetryTarget.PolicyRateLimiter);
            var resolvedToken = _registry.Get<IReportable>(CoreTelemetryTarget.TokenBucketLimiter);

            Assert.Same(gateMock, resolvedGate);
            Assert.Same(policyMock, resolvedPolicy);
            Assert.Same(tokenMock, resolvedToken);
        }
        finally
        {
            manager.Clear(dispose: true);
        }
    }

    private sealed class ConcurrencyGate : IReportable
    {
        public string GenerateReport() => nameof(ConcurrencyGate);
        public void WriteReportData(Utf8JsonWriter writer) {}
    }

    private sealed class PolicyRateLimiter : IReportable
    {
        public string GenerateReport() => nameof(PolicyRateLimiter);
        public void WriteReportData(Utf8JsonWriter writer) {}
    }

    private sealed class TokenBucketLimiter : IReportable
    {
        public string GenerateReport() => nameof(TokenBucketLimiter);
        public void WriteReportData(Utf8JsonWriter writer) {}
    }

    [Fact]
    public void WriteReportData_WhenFilteredByType_SerializesOnlyThatType()
    {
        var listener = new FakeTestListener("listener metrics");
        var protocol = new FakeTestProtocol("protocol metrics");

        _registry.Register<ITestListener>(NetworkTransport.TCP, listener);
        _registry.Register<ITestProtocol>(NetworkTransport.DATAGRAM, protocol);

        using var ms = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            _registry.WriteReportData<ITestListener>(writer);
        }
        string jsonReport = System.Text.Encoding.UTF8.GetString(ms.ToArray());

        Assert.Contains("listener metrics", jsonReport);
        Assert.DoesNotContain("protocol metrics", jsonReport);
    }

    [Fact]
    public void GenerateReport_WhenSubInterfaceRegistered_DeduplicatesEntries()
    {
        var listener = new FakeTestListener("dedup metrics");
        _registry.Register<ITestListener>(NetworkTransport.TCP, listener);

        string textReport = _registry.GenerateReport();
        int matchingLines = textReport
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.Contains(nameof(FakeTestListener), StringComparison.Ordinal));
        Assert.Equal(1, matchingLines);

        using var ms = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            _registry.WriteReportData(writer);
        }

        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        Assert.Equal(1, doc.RootElement.GetProperty("Registrations").GetArrayLength());
    }

    [Fact]
    public void Unregister_WhenAnotherInstanceSharesKey_KeepsItsSharedSlot()
    {
        var listener = new FakeTestListener("listener metrics");
        var protocol = new FakeTestProtocol("protocol metrics");
        _registry.Register<ITestListener>(NetworkTransport.TCP, listener);
        _registry.Register<ITestProtocol>(NetworkTransport.TCP, protocol);

        bool removed = _registry.Unregister<ITestListener>(NetworkTransport.TCP);

        Assert.True(removed);
        Assert.Null(_registry.Get<ITestListener>(NetworkTransport.TCP));
        Assert.Same(protocol, _registry.Get<IReportable>(NetworkTransport.TCP));
        Assert.Same(protocol, _registry.Get<ITestProtocol>(NetworkTransport.TCP));
    }

    [Fact]
    public void Unregister_WhenInstanceRegistered_RemovesItsOwnAliases()
    {
        var listener = new FakeTestListener("listener metrics");
        _registry.Register<ITestListener>(NetworkTransport.TCP, listener);

        _ = _registry.Unregister<ITestListener>(NetworkTransport.TCP);

        Assert.Null(_registry.Get<IReportable>(NetworkTransport.TCP));
        Assert.Null(_registry.Get<FakeTestListener>(NetworkTransport.TCP));
    }

    private interface ITestListener : IReportable {}
    private interface ITestProtocol : IReportable {}

    private sealed class FakeTestListener(string data) : ITestListener
    {
        public string Data { get; } = data;

        public void WriteReportData(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteString("Data", Data);
            writer.WriteEndObject();
        }

        public string GenerateReport() => Data;
    }

    private sealed class FakeTestProtocol(string data) : ITestProtocol
    {
        public string Data { get; } = data;

        public void WriteReportData(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteString("Data", Data);
            writer.WriteEndObject();
        }

        public string GenerateReport() => Data;
    }

    private sealed class FakeReportable(string data) : IReportable
    {
        public string Data { get; } = data;

        public void WriteReportData(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            writer.WriteString("Data", Data);
            writer.WriteEndObject();
        }

        public string GenerateReport() => $"Data: {Data}";
    }
}
