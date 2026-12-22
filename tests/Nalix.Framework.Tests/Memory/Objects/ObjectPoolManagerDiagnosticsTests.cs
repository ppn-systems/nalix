// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Nalix.Environment.Configuration;
using Nalix.Framework;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Options;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Memory.Objects;

[Collection(TestCollections.ObjectPoolDiagnostics)]
public sealed class ObjectPoolManagerDiagnosticsTests
{
    [Fact]
    public void Get_WhenDiagnosticsEnabled_TracksPeakOutstanding()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true };
        using ObjectPoolManager manager = new(config);

        // Rent 3 items
        TestPoolable item1 = manager.Get<TestPoolable>();
        TestPoolable item2 = manager.Get<TestPoolable>();
        _ = manager.Get<TestPoolable>();

        Assert.Equal(3L, (long)manager.GetTypeInfo<TestPoolable>()["PeakOutstanding"]);

        // Rent 1 more to hit peak of 4
        _ = manager.Get<TestPoolable>();
        Assert.Equal(4L, (long)manager.GetTypeInfo<TestPoolable>()["PeakOutstanding"]);

        // Return 2, peak should still be 4
        manager.Return(item1);
        manager.Return(item2);
        Assert.Equal(4L, (long)manager.GetTypeInfo<TestPoolable>()["PeakOutstanding"]);
        Assert.Equal(2L, (long)manager.GetTypeInfo<TestPoolable>()["Outstanding"]);
    }

    [Fact]
    public void GenerateReport_WithDiagnostics_IncludesLifetimeMetrics()
    {
        // Use a private config instance to avoid interference with other tests using the singleton
        ObjectPoolOptions config = new() { EnableDiagnostics = true };

        using ObjectPoolManager manager = new(config);

        TestPoolable item = manager.Get<TestPoolable>();

        // Wait just long enough for the lifetime metric to register a non-zero value
        SpinWait.SpinUntil(() => false, 50);

        manager.Return(item);

        string report = "";
        bool found = SpinWait.SpinUntil(() =>
        {
            report = manager.GenerateReport();
            return report.Contains("Lifetime (ms)");
        }, 1000);

        Assert.True(found, $"Report should contain Lifetime metrics. Full report:\n{report}");
        Assert.Contains("Avg=", report);
        Assert.Contains("p95=", report);
        Assert.Contains("Max=", report);

        using System.IO.MemoryStream ms = new();
        using (System.Text.Json.Utf8JsonWriter writer = new(ms))
        {
            manager.WriteReportData(writer);
        }

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(ms.ToArray());
        System.Text.Json.JsonElement poolEntry = doc.RootElement.GetProperty("Pools")[0];
        Assert.True(poolEntry.TryGetProperty("LifetimeAvgMs", out _));
        Assert.True(poolEntry.TryGetProperty("LifetimeP95Ms", out _));
        Assert.True(poolEntry.TryGetProperty("LifetimeMaxMs", out _));
    }

    [Fact]
    public void ResetMetrics_AfterCreatingAndClearingObjects_ZeroesTheReportTotals()
    {
        ObjectPoolOptions config = new() { EnableObjectTrimming = false, DefaultPreallocate = 0 };
        using ObjectPoolManager manager = new(config);

        TestPoolable first = manager.Get<TestPoolable>();
        TestPoolable second = manager.Get<TestPoolable>();
        manager.Return(first);
        manager.Return(second);
        Assert.True(manager.ClearPool<TestPoolable>() > 0);

        (long created, long disposed) = ReadReportTotals(manager);
        Assert.True(created > 0);
        Assert.True(disposed > 0);

        manager.ResetMetrics();

        // The per-type counters go back to zero, so the manager-wide totals in the report do too.
        Assert.Equal((0L, 0L), ReadReportTotals(manager));
        Assert.Equal(0L, (long)manager.GetTypeInfo<TestPoolable>()["TotalCreated"]);
    }

    [Fact]
    public void ResetStatistics_AfterCreatingAndClearingObjects_ZeroesTheReportTotals()
    {
        ObjectPoolOptions config = new() { EnableObjectTrimming = false, DefaultPreallocate = 0 };
        using ObjectPoolManager manager = new(config);

        TestPoolable first = manager.Get<TestPoolable>();
        TestPoolable second = manager.Get<TestPoolable>();
        manager.Return(first);
        manager.Return(second);
        Assert.Equal(2, manager.ClearPool<TestPoolable>());
        Assert.Equal((2L, 2L), ReadReportTotals(manager));

        manager.ResetStatistics();

        // The manager-wide totals start again with the uptime the creation rate divides them by.
        Assert.Equal((0L, 0L), ReadReportTotals(manager));

        // They count again from there; the per-type count keeps the whole run.
        TestPoolable third = manager.Get<TestPoolable>();
        manager.Return(third);
        Assert.Equal((1L, 0L), ReadReportTotals(manager));
        Assert.Equal(3L, (long)manager.GetTypeInfo<TestPoolable>()["TotalCreated"]);
    }

    private static (long Created, long Disposed) ReadReportTotals(ObjectPoolManager manager)
    {
        using System.IO.MemoryStream ms = new();
        using (System.Text.Json.Utf8JsonWriter writer = new(ms))
        {
            manager.WriteReportData(writer);
        }

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(ms.ToArray());
        return (doc.RootElement.GetProperty("TotalCreated").GetInt64(), doc.RootElement.GetProperty("TotalDisposed").GetInt64());
    }

    [Fact]
    public void GetTypeInfo_WhenNothingReturnedYet_ReportsZeroAverageLifetime()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false };
        using ObjectPoolManager manager = new(config);

        _ = manager.Get<TestPoolable>();

        double avgMs = (double)manager.GetTypeInfo<TestPoolable>()["AvgLifetimeMs"];

        Assert.False(double.IsNaN(avgMs));
        Assert.Equal(0.0, avgMs);
    }

    [Fact]
    public void GetTypeInfo_WithFewerSamplesThanReservoir_P95IgnoresEmptySlots()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false };
        using ObjectPoolManager manager = new(config);

        TestPoolable[] items = [manager.Get<TestPoolable>(), manager.Get<TestPoolable>(), manager.Get<TestPoolable>()];
        Thread.Sleep(30);
        foreach (TestPoolable item in items)
        {
            manager.Return(item);
        }

        Dictionary<string, object> info = manager.GetTypeInfo<TestPoolable>();

        // Every object was out for at least 30 ms, so no percentile of their lifetimes can be near zero.
        Assert.True((double)info["p95LifetimeMs"] >= 20.0, $"p95LifetimeMs was {info["p95LifetimeMs"]}");
        Assert.True((double)info["p95LifetimeMs"] <= (double)info["MaxLifetimeMs"]);
    }

    [Fact]
    public void Get_WhenDiagnosticsEnabledAndEveryObjectReturned_DoesNotAccumulateSentinelTrackerEntries()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false };
        using ObjectPoolManager manager = new(config);

        for (int i = 0; i < 5000; i++)
        {
            manager.Return(manager.Get<TestPoolable>());
        }

        object tracker = typeof(ObjectPoolManager)
            .GetField("_sentinelTracker", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(manager)!;
        int count = ((System.Collections.ICollection)tracker).Count;

        // No report was generated, which used to be the only place the tracker was pruned.
        Assert.True(count <= 1000, $"Tracker retained {count} entries for 5000 returned objects.");
    }

    [Fact]
    public void ResetMetrics_WhileObjectsAreOutstanding_KeepsOutstandingCount()
    {
        ObjectPoolOptions config = new() { EnableObjectTrimming = false, DefaultPreallocate = 0 };
        using ObjectPoolManager manager = new(config);

        TestPoolable[] items = [manager.Get<TestPoolable>(), manager.Get<TestPoolable>(), manager.Get<TestPoolable>()];

        manager.ResetMetrics();
        Assert.Equal(0L, (long)manager.GetTypeInfo<TestPoolable>()["TotalGets"]);
        Assert.Equal(3L, (long)manager.GetTypeInfo<TestPoolable>()["Outstanding"]);

        foreach (TestPoolable item in items)
        {
            manager.Return(item);
        }

        Assert.Equal(0L, (long)manager.GetTypeInfo<TestPoolable>()["Outstanding"]);

        // The three returns must not hide objects rented afterwards.
        TestPoolable[] again = [manager.Get<TestPoolable>(), manager.Get<TestPoolable>()];
        Assert.Equal(2L, (long)manager.GetTypeInfo<TestPoolable>()["Outstanding"]);

        foreach (TestPoolable item in again)
        {
            manager.Return(item);
        }
    }

    [Fact]
    public void ResetMetrics_WithDiagnostics_ClearsPeakAndLifetimeFigures()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false };
        using ObjectPoolManager manager = new(config);

        TestPoolable[] items = [manager.Get<TestPoolable>(), manager.Get<TestPoolable>(), manager.Get<TestPoolable>()];
        Thread.Sleep(20);
        foreach (TestPoolable item in items)
        {
            manager.Return(item);
        }

        manager.ResetMetrics();

        Dictionary<string, object> info = manager.GetTypeInfo<TestPoolable>();
        Assert.Equal(0L, (long)info["PeakOutstanding"]);
        Assert.Equal(0L, (long)info["TrimCount"]);
        Assert.Equal(0.0, (double)info["AvgLifetimeMs"]);
        Assert.Equal(0.0, (double)info["MaxLifetimeMs"]);
        Assert.Equal(0.0, (double)info["p95LifetimeMs"]);
    }

    [Fact]
    public void GenerateReport_WhenObjectsExceedThreshold_ListsSuspiciousObjects()
    {
        ObjectPoolOptions config = ConfigurationManager.Instance.Get<ObjectPoolOptions>();
        bool originalDiagnostics = config.EnableDiagnostics;
        int originalThreshold = config.SuspiciousThresholdSeconds;
        config.EnableDiagnostics = true;
        config.SuspiciousThresholdSeconds = 0; // Trigger immediately for test

        try
        {
            using ObjectPoolManager manager = new();

            TestPoolable item = manager.Get<TestPoolable>();

            // Spin until ConcurrentBag's iterator can observe the item
            string report = "";
            bool found = SpinWait.SpinUntil(() =>
            {
                report = manager.GenerateReport();
                return report.Contains("Suspicious Objects") && report.Contains(nameof(TestPoolable));
            }, 1000);

            Assert.True(found, $"Report should contain suspicious objects. Full report:\n{report}");
            Assert.Contains("Suspicious Objects", report);
            Assert.Contains(nameof(TestPoolable), report);
        }
        finally
        {
            config.EnableDiagnostics = originalDiagnostics;
            config.SuspiciousThresholdSeconds = originalThreshold;
        }
    }

    [Fact]
    public void PerformHealthCheck_LifetimeMissesWithoutNewTraffic_DoesNotSpamPoolFailure()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false };
        using ObjectPoolManager manager = new(config);
        SetDefaultMaxPoolSize(manager, 16);
        using DiagnosticCollector collector = new(DiagnosticsEvents.Memory.PoolFailure,
            payload => DiagnosticCollector.GetProperty<string>(payload, "Type") == "HealthCheckPoolable");

        for (int i = 0; i < 32; i++)
        {
            _ = manager.Get<HealthCheckPoolable>();
        }

        Assert.Equal(1, manager.PerformHealthCheck());
        lock (collector.Events)
        {
            Assert.Equal(1, collector.Events.Count);
        }

        Assert.Equal(0, manager.PerformHealthCheck());
        lock (collector.Events)
        {
            Assert.Equal(1, collector.Events.Count);
        }
    }

    [Fact]
    public void PerformHealthCheck_LowSampleMisses_AreWarmingNotUnhealthy()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false, DefaultPreallocate = 0 };
        using ObjectPoolManager manager = new(config);
        using DiagnosticCollector collector = new(DiagnosticsEvents.Memory.PoolFailure,
            payload => DiagnosticCollector.GetProperty<string>(payload, "Type") == "HealthCheckPoolable");

        for (int i = 0; i < 6; i++)
        {
            _ = manager.Get<HealthCheckPoolable>();
        }

        Assert.Equal(0, manager.PerformHealthCheck());
        lock (collector.Events)
        {
            Assert.Empty(collector.Events);
        }
        Assert.Equal("Warming", manager.GetTypeInfo<HealthCheckPoolable>()["Status"]);
    }

    [Fact]
    public void PerformHealthCheck_HealthyWindowAfterFailure_ResetsStatus()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false };
        using ObjectPoolManager manager = new(config);
        SetDefaultMaxPoolSize(manager, 16);
        List<HealthCheckPoolable> rented = new(32);

        for (int i = 0; i < 32; i++)
        {
            rented.Add(manager.Get<HealthCheckPoolable>());
        }

        Assert.Equal(1, manager.PerformHealthCheck());

        for (int i = 0; i < rented.Count; i++)
        {
            manager.Return(rented[i]);
        }

        for (int i = 0; i < 32; i++)
        {
            HealthCheckPoolable item = manager.Get<HealthCheckPoolable>();
            manager.Return(item);
        }

        Assert.Equal(0, manager.PerformHealthCheck());
        Assert.Equal("OK", manager.GetTypeInfo<HealthCheckPoolable>()["Status"]);
    }

    [Fact]
    public void PerformHealthCheck_PoolFailurePayload_UsesReadableGenericTypeName()
    {
        ObjectPoolOptions config = new() { EnableDiagnostics = true, EnableObjectTrimming = false, DefaultPreallocate = 0 };
        using ObjectPoolManager manager = new(config);
        SetDefaultMaxPoolSize(manager, 16);
        using DiagnosticCollector collector = new(DiagnosticsEvents.Memory.PoolFailure,
            payload => DiagnosticCollector.GetProperty<string>(payload, "Type") == "GenericPoolable<HealthCheckPoolable>");

        for (int i = 0; i < 32; i++)
        {
            _ = manager.Get<GenericPoolable<HealthCheckPoolable>>();
        }

        Assert.Equal(1, manager.PerformHealthCheck());
        object payload;
        lock (collector.Events)
        {
            payload = Assert.Single(collector.Events);
        }

        Assert.Equal("GenericPoolable<HealthCheckPoolable>", DiagnosticCollector.GetProperty<string>(payload, "Type"));
        Assert.Equal(32L, DiagnosticCollector.GetProperty<long>(payload, "WindowGets"));
        Assert.Equal(32L, DiagnosticCollector.GetProperty<long>(payload, "WindowMisses"));
        Assert.Equal("CapacityPressure", DiagnosticCollector.GetProperty<string>(payload, "Reason"));
    }

    /// <summary>
    /// Overrides the default max pool size via reflection to allow health check tests
    /// to exceed pool capacity with a small number of gets (32).
    /// </summary>
    private static void SetDefaultMaxPoolSize(ObjectPoolManager manager, int size)
    {
        typeof(ObjectPoolManager)
            .GetField("_defaultMaxPoolSize", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(manager, size);
    }

    [Fact]
    public void Finalizer_WhenLeakedObjectCollected_IncrementsLeakCount()
    {
        ObjectPoolOptions config = new()
        {
            EnableDiagnostics = true,
            EnableLeakDetection = true
        };

        using ObjectPoolManager manager = new(config);

        // Rent and drop reference (leak)
        this.CreateLeak(manager);

        // Force GC
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        System.GC.Collect();

        string report = manager.GenerateReport();
        Assert.Contains("GC Leak Detected", report);
        Assert.True(Framework.Memory.Internal.PoolTypes.PoolSentinel.TotalLeaked > 0);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void CreateLeak(ObjectPoolManager manager) => _ = manager.Get<TestPoolable>();

    private sealed class DiagnosticCollector : IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _eventName;
        private readonly Func<object, bool>? _filter;
        private IDisposable? _listenerSubscription;

        public DiagnosticCollector(string eventName, Func<object, bool>? filter = null)
        {
            _eventName = eventName;
            _filter = filter;
            _listenerSubscription = DiagnosticsEvents.Source.Subscribe(this, name => name == _eventName);
        }

        public List<object> Events { get; } = [];

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Key == _eventName && value.Value != null)
            {
                if (_filter == null || _filter(value.Value))
                {
                    lock (this.Events)
                    {
                        this.Events.Add(value.Value);
                    }
                }
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            _listenerSubscription?.Dispose();
        }

        public static T? GetProperty<T>(object payload, string name)
        {
            if (payload is Nalix.Abstractions.Diagnostics.DiagnosticLog log)
            {
                if (name == "Tag")
                {
                    if (log.Tag is T tTag) return tTag;
                    return default;
                }
                if (name == "Exception")
                {
                    if (log.Exception is T tEx) return tEx;
                    return default;
                }

                string kebabName = name switch
                {
                    "Type" => "type",
                    "WindowGets" => "window-gets",
                    "WindowMisses" => "window-misses",
                    "Reason" => "reason",
                    _ => name.ToLowerInvariant()
                };

                string search = kebabName + "=";
                int idx = log.Message.IndexOf(search, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    int start = idx + search.Length;
                    int end = log.Message.IndexOf(' ', start);
                    string valStr = end >= 0 ? log.Message[start..end] : log.Message[start..];

                    if (typeof(T) == typeof(string))
                    {
                        if (name == "Reason")
                        {
                            if (valStr == "capacity-pressure") valStr = "CapacityPressure";
                            else if (valStr == "high-window-miss-rate") valStr = "HighWindowMissRate";
                        }
                        return (T)(object)valStr;
                    }
                    if (typeof(T) == typeof(long))
                    {
                        if (long.TryParse(valStr, System.Globalization.CultureInfo.InvariantCulture, out long lVal))
                        {
                            return (T)(object)lVal;
                        }
                    }
                    if (typeof(T) == typeof(int))
                    {
                        if (int.TryParse(valStr, System.Globalization.CultureInfo.InvariantCulture, out int iVal))
                        {
                            return (T)(object)iVal;
                        }
                    }
                }
            }

            PropertyInfo? property = payload.GetType().GetProperty(name);
            if (property == null) return default;

            object? val = property.GetValue(payload);
            if (val is T t) return t;
            return default;
        }
    }
}
