// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Options;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Memory.Objects;

/// <summary>The figures of a report: they agree with each other, and say nothing that was not measured.</summary>
[Collection(TestCollections.ObjectPoolDiagnostics)]
public sealed class ObjectPoolManagerReportTests
{
    private static readonly string[] s_totals =
    [
        "TotalGetOperations",
        "TotalReturnOperations",
        "TotalCacheHits",
        "TotalCacheMisses",
        "TotalCreated",
        "TotalDisposed",
    ];

    [Fact]
    public async Task WriteReportData_WhileThreadsRentAndReturn_IsConsistentInEveryReport()
    {
        const int Workers = 4;
        const int Reports = 400;

        using ObjectPoolManager manager = new(new ObjectPoolOptions
        {
            EnableObjectTrimming = false,
            DefaultPreallocate = 0,
            EnableDiagnostics = true, // Lifetimes are measured while the reports are written.
        });
        _ = manager.SetMaxCapacity<GenericPoolable<int>>(64);
        _ = manager.SetMaxCapacity<GenericPoolable<long>>(2); // Full most of the time: returns are dropped.
        _ = manager.SetMaxCapacity<GenericPoolable<byte>>(64);
        MakeUnhealthy<GenericPoolable<char>>(manager);

        int written = 0;
        long[] rented = new long[3];
        using Barrier start = new(Workers + 1);
        Stopwatch deadline = Stopwatch.StartNew();

        Task[] workers = [.. Enumerable.Range(0, Workers).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            while (Volatile.Read(ref written) < Reports && deadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                Interlocked.Add(ref rented[0], RentAndReturn<GenericPoolable<int>>(manager, 8));
                Interlocked.Add(ref rented[1], RentAndReturn<GenericPoolable<long>>(manager, 8));
                Interlocked.Add(ref rented[2], RentAndReturn<GenericPoolable<byte>>(manager, 3));
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];

        start.SignalAndWait();
        long[] previous = new long[s_totals.Length];
        while (Volatile.Read(ref written) < Reports && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            using JsonDocument report = PoolReportJson.Read(manager);
            AssertConsistent(report.RootElement, previous);
            _ = Interlocked.Increment(ref written);
        }

        await Task.WhenAll(workers);

        long all = rented.Sum() + 64; // 64 gets made the fourth type unhealthy.
        using JsonDocument last = PoolReportJson.Read(manager);
        JsonElement root = last.RootElement;
        AssertConsistent(root, previous);
        Assert.Equal(all, root.GetProperty("TotalGetOperations").GetInt64());
        Assert.Equal(all, root.GetProperty("TotalReturnOperations").GetInt64());
        Assert.Equal(0L, root.GetProperty("NetObjects").GetInt64());
        Assert.Equal(rented[0], Row<GenericPoolable<int>>(root).GetProperty("Gets").GetInt64());
        Assert.Equal(rented[1], Row<GenericPoolable<long>>(root).GetProperty("Gets").GetInt64());
        Assert.Equal(rented[2], Row<GenericPoolable<byte>>(root).GetProperty("Gets").GetInt64());
        AssertEveryObjectAccountedFor(root);
        Assert.Equal(JsonValueKind.Number, Row<GenericPoolable<int>>(root).GetProperty("LifetimeAvgMs").ValueKind);
    }

    [Fact]
    public async Task GetTypeInfo_WhileObjectsAreReturnedByOtherThreads_NeverRecordsAPeakAboveWhatWasOut()
    {
        const int Pairs = 2;
        const int MostOut = 2;

        using ObjectPoolManager manager = CreateManager();
        ConcurrentQueue<GenericPoolable<int>> queue = new();
        using SemaphoreSlim free = new(MostOut);
        Stopwatch running = Stopwatch.StartNew();
        TimeSpan duration = TimeSpan.FromSeconds(3);

        // Some threads only rent and others only return, so gets and returns land on different processors' counts.
        Task[] renters = StartThreads(Pairs, () =>
        {
            while (running.Elapsed < duration)
            {
                if (free.Wait(1))
                {
                    queue.Enqueue(manager.Get<GenericPoolable<int>>());
                }
            }
        });
        Task[] returners = StartThreads(Pairs, () =>
        {
            while (running.Elapsed < duration)
            {
                if (queue.TryDequeue(out GenericPoolable<int>? item))
                {
                    manager.Return(item);
                    _ = free.Release();
                }
            }
        });

        long peak = 0;
        while (running.Elapsed < duration && peak <= MostOut)
        {
            using JsonDocument report = PoolReportJson.Read(manager);
            // The first reports can come before the pool, or before its counts.
            if (report.RootElement.GetProperty("Pools").GetArrayLength() > 0
                && Row<GenericPoolable<int>>(report.RootElement).TryGetProperty("PeakOutstanding", out JsonElement value))
            {
                peak = value.GetInt64();
            }
        }

        await Task.WhenAll([.. renters, .. returners]);

        Assert.True(peak <= MostOut, $"PeakOutstanding {peak} with at most {MostOut} out.");
    }

    [Fact]
    public async Task GetTypeInfo_WhileMetricsAreReset_NeverShowsAFigureAboveTheMaximum()
    {
        using ObjectPoolManager manager = new(new ObjectPoolOptions { EnableObjectTrimming = false, EnableDiagnostics = true });
        Stopwatch running = Stopwatch.StartNew();
        TimeSpan duration = TimeSpan.FromSeconds(3);

        Task[] workers = StartThreads(3, () =>
        {
            while (running.Elapsed < duration)
            {
                _ = RentAndReturn<GenericPoolable<int>>(manager, 4);
            }
        });

        string? violation = null;
        while (running.Elapsed < duration && violation is null)
        {
            manager.ResetMetrics();
            violation = AboveTheMaximum(manager);
        }

        await Task.WhenAll(workers);

        Assert.Null(violation);
        Assert.Null(AboveTheMaximum(manager)); // At rest.
    }

    [Fact]
    public void PerformHealthCheck_AcrossFailingIdleAndHealthyWindows_CountsFromTheSecondFailure()
    {
        using ObjectPoolManager manager = CreateManager();
        _ = manager.SetMaxCapacity<GenericPoolable<int>>(16);

        // First failing window.
        _ = RentAndReturn<GenericPoolable<int>>(manager, 64);
        Assert.Equal(1, manager.PerformHealthCheck());
        AssertHealth(manager, unhealthy: 0, status: "Fail (1)");

        // Second failing window.
        _ = RentAndReturn<GenericPoolable<int>>(manager, 64);
        Assert.Equal(1, manager.PerformHealthCheck());
        AssertHealth(manager, unhealthy: 1, status: "Unhealthy");

        // Idle window: the check does not count the pool, but its state stays.
        Assert.Equal(0, manager.PerformHealthCheck());
        AssertHealth(manager, unhealthy: 1, status: "Unhealthy");

        // Healthy window.
        for (int i = 0; i < 64; i++)
        {
            manager.Return(manager.Get<GenericPoolable<int>>());
        }

        Assert.Equal(0, manager.PerformHealthCheck());
        AssertHealth(manager, unhealthy: 0, status: "OK");
    }

    [Fact]
    public void ResetMetrics_WhilePoolIsUnhealthy_LeavesNoUnhealthyPool()
    {
        using ObjectPoolManager manager = CreateManager();
        MakeUnhealthy<GenericPoolable<int>>(manager);
        Assert.Equal(1, manager.UnhealthyPoolCount);

        manager.ResetMetrics();

        Assert.Equal(0, manager.UnhealthyPoolCount);
        using JsonDocument report = PoolReportJson.Read(manager);
        Assert.Equal(0, report.RootElement.GetProperty("UnhealthyPoolCount").GetInt32());
        Assert.False(report.RootElement.TryGetProperty("UnhealthyPools", out _));
    }

    [Fact]
    public void GetTypeInfo_AfterAGrownPoolServesFromItsCache_IsOk()
    {
        using ObjectPoolManager manager = CreateManager();
        _ = manager.Prealloc<GenericPoolable<int>>(8);
        _ = RentAndReturn<GenericPoolable<int>>(manager, 20); // 12 misses while it grows to 20.
        for (int i = 0; i < 10_000; i++)
        {
            manager.Return(manager.Get<GenericPoolable<int>>());
        }

        _ = manager.PerformHealthCheck();

        Assert.Equal("OK", manager.GetTypeInfo<GenericPoolable<int>>()["Status"]);
    }

    [Fact]
    public void GetTypeInfo_WhileAWindowOfMissesIsExcused_IsWarming()
    {
        using ObjectPoolManager manager = CreateManager();
        _ = RentAndReturn<GenericPoolable<int>>(manager, 64); // All misses, far below the capacity.
        Assert.Equal("Warming", manager.GetTypeInfo<GenericPoolable<int>>()["Status"]); // Not judged yet.

        Assert.Equal(0, manager.PerformHealthCheck());
        Assert.Equal("Warming", manager.GetTypeInfo<GenericPoolable<int>>()["Status"]);

        // A window with too few gets to be judged leaves the state.
        _ = RentAndReturn<GenericPoolable<int>>(manager, 4);
        _ = manager.PerformHealthCheck();
        Assert.Equal("Warming", manager.GetTypeInfo<GenericPoolable<int>>()["Status"]);

        for (int i = 0; i < 64; i++)
        {
            manager.Return(manager.Get<GenericPoolable<int>>());
        }

        _ = manager.PerformHealthCheck();
        Assert.Equal("OK", manager.GetTypeInfo<GenericPoolable<int>>()["Status"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteReportData_BeforeAnyHealthCheck_HasNoCheckTime(bool trimming)
    {
        using ObjectPoolManager manager = new(new ObjectPoolOptions { EnableObjectTrimming = trimming });

        using (JsonDocument report = PoolReportJson.Read(manager))
        {
            Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("LastHealthCheckTicks").ValueKind);
        }

        Assert.Contains("Last Heal              : never", manager.GenerateReport(), StringComparison.Ordinal);

        long before = DateTime.UtcNow.Ticks;
        _ = manager.PerformHealthCheck();
        long after = DateTime.UtcNow.Ticks;

        using JsonDocument checkedReport = PoolReportJson.Read(manager);
        long ticks = checkedReport.RootElement.GetProperty("LastHealthCheckTicks").GetInt64();
        Assert.InRange(ticks, before, after);
        string time = new DateTime(ticks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains($"Last Heal              : {time} UTC", manager.GenerateReport(), StringComparison.Ordinal);
    }

    [Fact]
    public void WriteReportData_WithoutDiagnostics_DoesNotReportALeakCount()
    {
        ObjectPoolOptions options = new() { EnableObjectTrimming = false, EnableLeakDetection = true };
        using ObjectPoolManager manager = new(options);
        manager.Return(manager.Get<GenericPoolable<int>>());

        using (JsonDocument report = PoolReportJson.Read(manager))
        {
            Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("TotalLeaked").ValueKind);
        }

        Assert.Contains("leak detection is off", manager.GenerateReport(), StringComparison.Ordinal);

        options.EnableDiagnostics = true;
        manager.Return(manager.Get<GenericPoolable<int>>());
        AssertLeakCountIsANumber(manager);

        // Sentinels exist now, so the count stays meaningful after diagnostics are switched off again.
        options.EnableDiagnostics = false;
        AssertLeakCountIsANumber(manager);
    }

    [Fact]
    public void WriteReportData_AfterClearingTrimmingAndOverfilling_CountsEveryDisposedObject()
    {
        using ObjectPoolManager manager = CreateManager();
        _ = manager.SetMaxCapacity<GenericPoolable<long>>(4);
        _ = manager.SetMaxCapacity<GenericPoolable<byte>>(16);

        _ = manager.Prealloc<GenericPoolable<int>>(3);
        _ = RentAndReturn<GenericPoolable<int>>(manager, 10);
        Assert.Equal(10, manager.ClearPool<GenericPoolable<int>>());
        _ = RentAndReturn<GenericPoolable<long>>(manager, 10); // 6 refused.
        _ = RentAndReturn<GenericPoolable<byte>>(manager, 20); // 4 refused.
        Assert.Equal(8, manager.GetTypedPool<GenericPoolable<byte>>().Trim(50));
        GenericPoolable<char>[] out3 = [manager.Get<GenericPoolable<char>>(), manager.Get<GenericPoolable<char>>(), manager.Get<GenericPoolable<char>>()];

        using (JsonDocument report = PoolReportJson.Read(manager))
        {
            Assert.Equal(10 + 6 + 4 + 8, report.RootElement.GetProperty("TotalDisposed").GetInt64());
            Assert.Equal(10 + 10 + 20 + 3, report.RootElement.GetProperty("TotalCreated").GetInt64());
            AssertEveryObjectAccountedFor(report.RootElement);
        }

        Assert.Equal(4 + 8, manager.ClearAllPools());

        using (JsonDocument report = PoolReportJson.Read(manager))
        {
            Assert.Equal(10 + 6 + 4 + 8 + 4 + 8, report.RootElement.GetProperty("TotalDisposed").GetInt64());
            AssertEveryObjectAccountedFor(report.RootElement);
        }

        manager.ResetStatistics();
        _ = RentAndReturn<GenericPoolable<long>>(manager, 10); // 6 refused again.

        using (JsonDocument report = PoolReportJson.Read(manager))
        {
            Assert.Equal(6, report.RootElement.GetProperty("TotalDisposed").GetInt64());
            Assert.Equal(10, report.RootElement.GetProperty("TotalCreated").GetInt64());
        }

        foreach (GenericPoolable<char> item in out3)
        {
            manager.Return(item);
        }
    }

    [Fact]
    public void WriteReportData_AfterDiagnosticsAreSwitchedOn_AveragesOnlyMeasuredLifetimes()
    {
        ObjectPoolOptions options = new() { EnableObjectTrimming = false };
        using ObjectPoolManager manager = new(options);
        for (int i = 0; i < 100; i++)
        {
            manager.Return(manager.Get<GenericPoolable<int>>());
        }

        GenericPoolable<int> rentedBefore = manager.Get<GenericPoolable<int>>();
        options.EnableDiagnostics = true;
        manager.Return(rentedBefore);

        using (JsonDocument report = PoolReportJson.Read(manager))
        {
            // Returns, but none of them measured.
            Assert.Equal(JsonValueKind.Null, Row<GenericPoolable<int>>(report.RootElement).GetProperty("LifetimeAvgMs").ValueKind);
        }

        GenericPoolable<int> measured = manager.Get<GenericPoolable<int>>();
        long rentedAt = Stopwatch.GetTimestamp();
        _ = SpinWait.SpinUntil(() => Stopwatch.GetElapsedTime(rentedAt) >= TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(5));
        manager.Return(measured);

        Assert.True((double)manager.GetTypeInfo<GenericPoolable<int>>()["AvgLifetimeMs"] >= 29.0);
        using JsonDocument after = PoolReportJson.Read(manager);
        Assert.True(Row<GenericPoolable<int>>(after.RootElement).GetProperty("LifetimeAvgMs").GetDouble() >= 29.0);
    }

    [Fact]
    public void Uptime_WhenTheStartTimeIsInTheFuture_StaysPositive()
    {
        using ObjectPoolManager manager = CreateManager();
        manager.Return(manager.Get<GenericPoolable<int>>());

        // What a system clock set back by an hour looks like.
        manager._startTime = DateTime.UtcNow.AddHours(1);

        using JsonDocument report = PoolReportJson.Read(manager);
        Assert.True(report.RootElement.GetProperty("UptimeSeconds").GetDouble() > 0);
        Assert.True(report.RootElement.GetProperty("Throughput").GetDouble() > 0);
        Assert.True(report.RootElement.GetProperty("CreationRate").GetDouble() > 0);
    }

    [Fact]
    public void ResetStatistics_AfterALongRun_RestartsTheUptime()
    {
        using ObjectPoolManager manager = CreateManager();
        manager._uptimeStart = Stopwatch.GetTimestamp() - (3600 * Stopwatch.Frequency);

        manager.ResetStatistics();

        Assert.True(manager.Uptime < TimeSpan.FromMinutes(1), $"Uptime after reset: {manager.Uptime}");
    }

    private static Task[] StartThreads(int count, Action body)
        => [.. Enumerable.Range(0, count).Select(_ => Task.Factory.StartNew(
            body, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default))];

    private static string? AboveTheMaximum(ObjectPoolManager manager)
    {
        Dictionary<string, object> info = manager.GetTypeInfo<GenericPoolable<int>>();
        if (!info.TryGetValue("MaxLifetimeMs", out object? value))
        {
            return null; // Not rented yet.
        }

        double max = (double)value;
        double average = (double)info["AvgLifetimeMs"];
        double p95 = (double)info["p95LifetimeMs"];
        return average > max || p95 > max ? $"avg={average} p95={p95} max={max}" : null;
    }

    private static ObjectPoolManager CreateManager()
        => new(new ObjectPoolOptions { EnableObjectTrimming = false, DefaultPreallocate = 0 });

    private static int RentAndReturn<T>(ObjectPoolManager manager, int count) where T : IPoolable, new()
    {
        T[] items = new T[count];
        for (int i = 0; i < count; i++)
        {
            items[i] = manager.Get<T>();
        }

        foreach (T item in items)
        {
            manager.Return(item);
        }

        return count;
    }

    // Capacity 0: every get misses and no window is excused. Two windows of 32 gets.
    private static void MakeUnhealthy<T>(ObjectPoolManager manager) where T : IPoolable, new()
    {
        _ = manager.SetMaxCapacity<T>(0);
        for (int window = 0; window < 2; window++)
        {
            _ = RentAndReturn<T>(manager, 32);
            _ = manager.PerformHealthCheck();
        }
    }

    private static JsonElement Row<T>(JsonElement report)
        => report.GetProperty("Pools").EnumerateArray().Single(row => row.GetProperty("Type").GetString() == typeof(T).FullName);

    private static void AssertConsistent(JsonElement report, long[] previous)
    {
        long gets = report.GetProperty("TotalGetOperations").GetInt64();
        long hits = report.GetProperty("TotalCacheHits").GetInt64();
        Assert.Equal(gets, hits + report.GetProperty("TotalCacheMisses").GetInt64());

        List<JsonElement> rows = [.. report.GetProperty("Pools").EnumerateArray()];
        Assert.Equal(gets, rows.Sum(row => row.GetProperty("Gets").GetInt64()));
        Assert.Equal(hits, rows.Sum(row => row.GetProperty("Hits").GetInt64()));
        Assert.Equal(report.GetProperty("TotalCacheMisses").GetInt64(), rows.Sum(row => row.GetProperty("Misses").GetInt64()));
        Assert.Equal(report.GetProperty("NetObjects").GetInt64(), rows.Sum(row => row.GetProperty("Outstanding").GetInt64()));
        Assert.Equal(gets == 0 ? 0.0 : hits / (double)gets * 100.0, report.GetProperty("CacheHitRate").GetDouble(), 9);

        int listed = report.TryGetProperty("UnhealthyPools", out JsonElement unhealthy) ? unhealthy.GetArrayLength() : 0;
        Assert.Equal(listed, report.GetProperty("UnhealthyPoolCount").GetInt32());

        for (int i = 0; i < s_totals.Length; i++)
        {
            long total = report.GetProperty(s_totals[i]).GetInt64();
            Assert.True(total >= previous[i], $"{s_totals[i]} fell from {previous[i]} to {total}");
            previous[i] = total;
        }

        foreach (JsonElement row in rows)
        {
            if (row.TryGetProperty("LifetimeMaxMs", out JsonElement max) && max.ValueKind == JsonValueKind.Number)
            {
                Assert.True(row.GetProperty("LifetimeAvgMs").GetDouble() <= max.GetDouble(), $"Average above the maximum: {row}");
                Assert.True(row.GetProperty("LifetimeP95Ms").GetDouble() <= max.GetDouble(), $"p95 above the maximum: {row}");
            }
        }

        foreach (JsonElement element in rows.Append(report))
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Number)
                {
                    Assert.True(property.Value.GetDouble() >= 0, $"{property.Name} is {property.Value}");
                }
            }
        }
    }

    // At rest, with thread-local caching off and no leak: created = available + outstanding + disposed.
    private static void AssertEveryObjectAccountedFor(JsonElement report)
    {
        long available = report.GetProperty("Pools").EnumerateArray().Sum(row => row.GetProperty("Available").GetInt64());
        Assert.Equal(
            report.GetProperty("TotalCreated").GetInt64(),
            available + report.GetProperty("NetObjects").GetInt64() + report.GetProperty("TotalDisposed").GetInt64());
    }

    private static void AssertHealth(ObjectPoolManager manager, int unhealthy, string status)
    {
        Assert.Equal(unhealthy, manager.UnhealthyPoolCount);
        Assert.Equal(status, manager.GetTypeInfo<GenericPoolable<int>>()["Status"]);

        using JsonDocument report = PoolReportJson.Read(manager);
        Assert.Equal(unhealthy, report.RootElement.GetProperty("UnhealthyPoolCount").GetInt32());
        Assert.Equal(status, Row<GenericPoolable<int>>(report.RootElement).GetProperty("Status").GetString());
        Assert.Equal(unhealthy > 0, report.RootElement.TryGetProperty("UnhealthyPools", out JsonElement list));
        if (unhealthy > 0)
        {
            Assert.Equal(typeof(GenericPoolable<int>).FullName, Assert.Single(list.EnumerateArray()).GetProperty("Type").GetString());
        }

        string text = manager.GenerateReport();
        Assert.Contains($"Unhealthy Pools        : {unhealthy}", text, StringComparison.Ordinal);
        Assert.Equal(unhealthy > 0, text.Contains("Consecutive Failures", StringComparison.Ordinal));
    }

    private static void AssertLeakCountIsANumber(ObjectPoolManager manager)
    {
        using JsonDocument report = PoolReportJson.Read(manager);
        Assert.Equal(JsonValueKind.Number, report.RootElement.GetProperty("TotalLeaked").ValueKind);
        Assert.DoesNotContain("leak detection is off", manager.GenerateReport(), StringComparison.Ordinal);
    }
}
