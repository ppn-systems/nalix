// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using Nalix.Framework.Extensions;
using Nalix.Framework.Memory.Internal.PoolTypes;
using Nalix.Framework.Memory.Pools;

namespace Nalix.Framework.Memory.Objects;

public sealed partial class ObjectPoolManager
{
    /// <summary>
    /// Generates a comprehensive report on the current state of all pools with detailed metrics.
    /// </summary>
    /// <returns>A string containing the detailed report.</returns>
    public string GenerateReport()
    {
        StringBuilder sb = new(4096);
        ReportSnapshot report = this.TAKE_REPORT_SNAPSHOT();

        // Header
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] ObjectPoolManager Status:");
        _ = sb.AppendLine();

        // Overall Statistics
        string lastCheck = report.LastHealthCheckTicks == 0
            ? "never"
            : new DateTime(report.LastHealthCheckTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

        _ = sb.AppendLine("======================================================================");
        _ = sb.AppendLine("Overall Statistics");
        _ = sb.AppendLine("======================================================================");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Last Heal              : {lastCheck}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Uptime                 : {report.Uptime.TotalHours:F2} hours ({report.Uptime.TotalSeconds:F0}s)");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Pools            : {report.Pools.Count} (Peak: {report.PeakPoolCount})");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Unhealthy Pools        : {report.Unhealthy.Count}");
        _ = sb.AppendLine();

        // Operation Statistics
        TypeCounts totals = report.Totals.Counts;
        _ = sb.AppendLine("Operation Statistics:");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Get Operations   : {totals.Gets:N0}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Return Operations: {totals.Returns:N0}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Net Objects            : {report.NetObjects:N0}");

        if (report.Uptime.TotalSeconds > 0)
        {
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Throughput             : {report.Throughput:F1} ops/s");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Creation Rate          : {report.CreationRate:F1} objects/s");
        }

        if (report.TotalLeaked is not long leaked)
        {
            _ = sb.AppendLine("GC Leak Detected       : leak detection is off (needs EnableDiagnostics)");
        }
        else if (_config.EnableLeakDetection)
        {
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"GC Leak Detected       : {leaked:N0} objects");
        }
        _ = sb.AppendLine();

        // Cache Performance
        _ = sb.AppendLine("Cache Performance:");
        if (totals.Gets > 0)
        {
            double hitRate = Percentage(totals.Hits, totals.Gets);
            double missRate = Percentage(totals.Misses, totals.Gets);
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Cache Hits             : {totals.Hits:N0} ({hitRate:F2}%)");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Cache Misses           : {totals.Misses:N0} ({missRate:F2}%)");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Overall Hit Rate       : {hitRate:F2}%");
        }
        else
        {
            _ = sb.AppendLine("Cache Hits             : 0 (0.00%)");
            _ = sb.AppendLine("Cache Misses           : 0 (0.00%)");
            _ = sb.AppendLine("Overall Hit Rate       : N/A");
        }
        _ = sb.AppendLine();

        // Configuration
        _ = sb.AppendLine("Configuration:");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Default Max s_pool Size: {_defaultMaxPoolSize}");
        _ = sb.AppendLine();

        // Pool Details
        _ = sb.AppendLine("========================================================================================================================");
        _ = sb.AppendLine("Object Details (Dashboard):");
        _ = sb.AppendLine("========================================================================================================================");
        _ = sb.AppendLine("TYPE                         | STORAGE (A/M)     | USAGE (O/P)       | TRAFFIC (G/R)     | FALLBACK | TRIMMED | HIT%   | STATUS");
        _ = sb.AppendLine("-----------------------------+-------------------+-------------------+-------------------+----------+---------+--------+-------");

        foreach (PoolSnapshot row in report.Pools)
        {
            string typeName = ReportExtensions.FormatTypeName(row.Type.Name, 28);
            string status = row.Status == "Unhealthy" ? "⚠ FAIL" : row.Status;

            string storage = ReportExtensions.FormatGroup(row.Available, row.MaxCapacity, compact: true);
            string usage = ReportExtensions.FormatGroup(row.Outstanding, row.PeakOutstanding, compact: true);
            string traffic = ReportExtensions.FormatGroup(row.Counts.Gets, row.Counts.Returns, compact: true);
            double hitPercent = Percentage(row.Counts.Hits, row.Counts.Gets);

            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"{typeName} | {storage,-17} | {usage,-17} | {traffic,-17} | {row.Counts.Misses.FormatCompact(),-8} | {row.Trimmed.FormatCompact(),-7} | {hitPercent,5:F1}% | {status}");

            if (_config.EnableDiagnostics && row.Metrics is { } metrics && Interlocked.Read(ref metrics.MeasuredReturns) > 0)
            {
                double avgMs = AverageLifetimeMs(metrics);
                double maxMs = metrics.MaxLifetimeTicks / (double)Stopwatch.Frequency * 1000.0;
                double p95Ms = this.CALCULATE_P95(metrics);
                _ = sb.AppendLine(CultureInfo.InvariantCulture, $"                             | Lifetime (ms): Avg={avgMs:F2}, p95={p95Ms:F2}, Max={maxMs:F2}");
            }
        }

        _ = sb.AppendLine("----------------------------------------------------------------------------------------------------------");
        _ = sb.AppendLine();

        // Suspicious Objects Section
        if (_config.EnableDiagnostics)
        {
            this.AppendSuspiciousObjects(sb);
        }

        // Pool Health Details
        if (report.Unhealthy.Count > 0)
        {
            _ = sb.AppendLine("Unhealthy Pools:");
            _ = sb.AppendLine("----------------------------------------------------------------------");
            _ = sb.AppendLine("TYPE                     | Consecutive Failures | Last Access");
            _ = sb.AppendLine("-------------------------+----------------------+---------------------");

            foreach (PoolSnapshot row in report.Unhealthy)
            {
                string typeName = row.Type.Name.Length > 24
                    ? $"{row.Type.Name.AsSpan(0, 21)}..."
                    : row.Type.Name.PadRight(24);

                _ = sb.AppendLine(CultureInfo.InvariantCulture, $"{typeName} | {row.ConsecutiveFailures,20} | {row.LastAccessUtc:HH:mm:ss}");
            }

            _ = sb.AppendLine("----------------------------------------------------------------------");
            _ = sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <inheritdoc/>
    public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        ReportSnapshot report = this.TAKE_REPORT_SNAPSHOT();
        TypeCounts totals = report.Totals.Counts;

        writer.WriteStartObject();
        writer.WriteString("UtcNow", DateTime.UtcNow);
        writer.WriteNumber("UptimeSeconds", report.Uptime.TotalSeconds);
        writer.WriteNumber(nameof(this.PoolCount), report.Pools.Count);
        writer.WriteNumber(nameof(this.PeakPoolCount), report.PeakPoolCount);
        writer.WriteNumber(nameof(this.UnhealthyPoolCount), report.Unhealthy.Count);
        writer.WriteNumber("DefaultMaxPoolSize", _defaultMaxPoolSize);
        writer.WriteString("StartTime", report.StartTime);
        WRITE_NUMBER_OR_NULL(writer, "LastHealthCheckTicks", report.LastHealthCheckTicks == 0 ? null : report.LastHealthCheckTicks);
        writer.WriteNumber(nameof(this.TotalGetOperations), totals.Gets);
        writer.WriteNumber(nameof(this.TotalReturnOperations), totals.Returns);
        writer.WriteNumber(nameof(this.TotalCacheHits), totals.Hits);
        writer.WriteNumber(nameof(this.TotalCacheMisses), totals.Misses);
        writer.WriteNumber("TotalCreated", report.Totals.Created);
        writer.WriteNumber("TotalDisposed", report.Totals.Disposed);
        WRITE_NUMBER_OR_NULL(writer, "TotalLeaked", report.TotalLeaked);
        writer.WriteNumber(nameof(this.CacheHitRate), Percentage(totals.Hits, totals.Gets));
        writer.WriteNumber("Throughput", report.Throughput);
        writer.WriteNumber("CreationRate", report.CreationRate);
        writer.WriteNumber("NetObjects", report.NetObjects);

        writer.WriteStartArray("Pools");
        foreach (PoolSnapshot row in report.Pools)
        {
            writer.WriteStartObject();
            writer.WriteString("Type", row.Type.FullName ?? row.Type.Name);
            writer.WriteNumber("Available", row.Available);
            writer.WriteNumber("MaxCapacity", row.MaxCapacity);
            writer.WriteBoolean("IsActive", row.IsActive);

            if (row.Metrics is { } metrics)
            {
                writer.WriteNumber("Gets", row.Counts.Gets);
                writer.WriteNumber("Hits", row.Counts.Hits);
                writer.WriteNumber("Misses", row.Counts.Misses);
                writer.WriteNumber("Trimmed", row.Trimmed);
                writer.WriteNumber("Dropped", row.Dropped);
                writer.WriteNumber("HitRate", Percentage(row.Counts.Hits, row.Counts.Gets));
                writer.WriteString("LastAccessUtc", row.LastAccessUtc);
                writer.WriteString("LastAccessType", row.LastAccessType);
                writer.WriteNumber("Outstanding", row.Outstanding);
                writer.WriteNumber("PeakOutstanding", row.PeakOutstanding);
                writer.WriteNumber("ConsecutiveFailures", row.ConsecutiveFailures);
                writer.WriteString("Status", row.Status);

                if (_config.EnableDiagnostics && row.Counts.Returns > 0)
                {
                    // Null, not 0, when none of the returns had a sentinel to measure it with.
                    bool measured = Interlocked.Read(ref metrics.MeasuredReturns) > 0;
                    WRITE_NUMBER_OR_NULL(writer, "LifetimeAvgMs", measured ? AverageLifetimeMs(metrics) : null);
                    WRITE_NUMBER_OR_NULL(writer, "LifetimeP95Ms", measured ? this.CALCULATE_P95(metrics) : null);
                    WRITE_NUMBER_OR_NULL(writer, "LifetimeMaxMs", measured ? metrics.MaxLifetimeTicks / (double)Stopwatch.Frequency * 1000.0 : null);
                }
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        if (report.Unhealthy.Count > 0)
        {
            writer.WriteStartArray("UnhealthyPools");
            foreach (PoolSnapshot row in report.Unhealthy)
            {
                writer.WriteStartObject();
                writer.WriteString("Type", row.Type.FullName ?? row.Type.Name);
                writer.WriteNumber("ConsecutiveFailures", row.ConsecutiveFailures);
                writer.WriteString("LastAccessUtc", row.LastAccessUtc);
                writer.WriteNumber("Outstanding", row.Outstanding);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }

    // Reads every per-type count once. All totals, rates, lists and rows of a report come from this, so they agree
    // with each other however much traffic runs while the report is written.
    private ReportSnapshot TAKE_REPORT_SNAPSHOT()
    {
        List<PoolSnapshot> pools = new(_poolDict.Count);
        long returns = 0, hits = 0, misses = 0, created = 0, disposed = 0, netObjects = 0;

        // The dictionary itself, not Values (see SumOverTypes). A pool gets its metrics after it is added here, so
        // every counted type has a row.
        foreach (KeyValuePair<Type, ObjectPool> kvp in _poolDict)
        {
            (int available, int maxCapacity, bool isActive) = kvp.Value.GetPoolStats(kvp.Key);
            PoolSnapshot row = new()
            {
                Type = kvp.Key,
                Available = available,
                MaxCapacity = maxCapacity,
                IsActive = isActive,
                LastAccessType = "None",
                Status = "OK",
            };

            if (_metricsDict.TryGetValue(kvp.Key, out PoolMetrics? metrics))
            {
                TypeCounts counts = metrics.ReadCounts();
                long outstanding = metrics.OutstandingOf(counts);
                int failures = Volatile.Read(ref metrics.ConsecutiveFailures);
                metrics.ObserveActivity(counts);
                metrics.RaisePeak(outstanding);

                row = row with
                {
                    Metrics = metrics,
                    Counts = counts,
                    Outstanding = outstanding,
                    PeakOutstanding = Interlocked.Read(ref metrics.PeakOutstanding),
                    Trimmed = Interlocked.Read(ref metrics.TrimCount),
                    Dropped = Interlocked.Read(ref metrics.TotalDropped),
                    ConsecutiveFailures = failures,
                    Status = GET_POOL_STATUS(failures, metrics, counts),
                    LastAccessUtc = metrics.LastAccessUtc,
                    LastAccessType = metrics.LastAccessType ?? "None",
                };

                returns += counts.Returns;
                hits += counts.Hits;
                misses += counts.Misses;
                created += counts.Misses + Interlocked.Read(ref metrics.Preallocated);
                disposed += Interlocked.Read(ref metrics.TotalDisposed) + row.Trimmed + row.Dropped;
                netObjects += outstanding;
            }

            pools.Add(row);
        }

        pools.Sort(static (a, b) => string.CompareOrdinal(a.Type.Name, b.Type.Name));

        List<PoolSnapshot> unhealthy = [];
        foreach (PoolSnapshot row in pools)
        {
            if (row.ConsecutiveFailures >= UnhealthyFailures)
            {
                unhealthy.Add(row);
            }
        }

        // Sentinels exist only with diagnostics: without one ever created, nothing was measured.
        bool leaksMeasured = _config.EnableDiagnostics || Volatile.Read(ref _sentinelCreated);

        return new ReportSnapshot(
            pools,
            unhealthy,
            this.SinceReset(new Totals(new TypeCounts(returns, hits, misses), created, disposed)),
            netObjects,
            this.Uptime,
            _startTime,
            Math.Max(Volatile.Read(ref _peakPoolCount), pools.Count),
            Interlocked.Read(ref _lastHealthCheckUtc),
            leaksMeasured ? PoolSentinel.TotalLeaked : null);
    }

    private static double AverageLifetimeMs(PoolMetrics metrics)
    {
        long measured = Interlocked.Read(ref metrics.MeasuredReturns);
        return measured > 0
            ? Interlocked.Read(ref metrics.TotalLifetimeTicks) / (double)measured / Stopwatch.Frequency * 1000.0
            : 0.0;
    }

    private static void WRITE_NUMBER_OR_NULL(System.Text.Json.Utf8JsonWriter writer, string name, long? value)
    {
        if (value is long number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static void WRITE_NUMBER_OR_NULL(System.Text.Json.Utf8JsonWriter writer, string name, double? value)
    {
        if (value is double number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private void AppendSuspiciousObjects(StringBuilder sb)
    {
        _ = sb.AppendLine("Suspicious Objects (Outstanding > " + _config.SuspiciousThresholdSeconds + "s):");
        _ = sb.AppendLine("----------------------------------------------------------------------------------------------");
        _ = sb.AppendLine("TYPE                     | Elapsed (s) | Stack Trace (first line)");
        _ = sb.AppendLine("----------------------------------------------------------------------------------------------");

        long now = Stopwatch.GetTimestamp();
        long thresholdTicks = _config.SuspiciousThresholdSeconds * Stopwatch.Frequency;
        int found = 0;

        // We prune stale references while scanning to prevent the bag from growing indefinitely.
        // Since ConcurrentBag is not easily pruned, we'll collect survivors and re-populate
        // ONLY if the bag has grown significantly (e.g. > 1000 items).
        List<WeakReference<PoolSentinel>> survivors = new();

        foreach (WeakReference<PoolSentinel> weakRef in _sentinelTracker)
        {
            if (weakRef.TryGetTarget(out PoolSentinel? sentinel))
            {
                if (sentinel.IsReturned)
                {
                    continue;
                }

                survivors.Add(weakRef);

                long elapsed = now - sentinel.RentTimestamp;
                if (elapsed >= thresholdTicks)
                {
                    found++;
                    double elapsedSec = elapsed / (double)Stopwatch.Frequency;

                    string typeName = sentinel.ObjectType.Name.Length > 24
                        ? $"{sentinel.ObjectType.Name.AsSpan(0, 21)}..."
                        : sentinel.ObjectType.Name.PadRight(24);

                    string stack = "N/A (CaptureStackTraces=false)";
                    if (!string.IsNullOrEmpty(sentinel.StackTrace))
                    {
                        int firstLineEnd = sentinel.StackTrace.IndexOf('\n', StringComparison.Ordinal);
                        stack = firstLineEnd > 0 ? sentinel.StackTrace[..firstLineEnd].Trim() : sentinel.StackTrace;
                    }

                    if (found <= 20)
                    {
                        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"{typeName} | {elapsedSec,11:F1} | {stack}");
                    }
                }
            }
        }

        if (_sentinelTracker.Count > 10000 && survivors.Count < _sentinelTracker.Count * 0.7)
        {
            ConcurrentBag<WeakReference<PoolSentinel>> newBag = new();
            foreach (WeakReference<PoolSentinel> wr in survivors)
            {
                newBag.Add(wr);
            }

            _sentinelTracker = newBag;
        }

        // Pruning: If the bag is much larger than current survivors, we might want to reset it.
        // For simplicity in this diagnostic path, we'll just show the count.
        if (found > 20)
        {
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"... and {found - 20} more suspicious objects.");
        }

        if (found == 0)
        {
            _ = sb.AppendLine("(None detected)");
        }

        _ = sb.AppendLine("----------------------------------------------------------------------------------------------");
        _ = sb.AppendLine();
    }

    /// <summary>One row of a report.</summary>
    private readonly record struct PoolSnapshot
    {
        public Type Type { get; init; }
        public PoolMetrics? Metrics { get; init; }
        public int Available { get; init; }
        public int MaxCapacity { get; init; }
        public bool IsActive { get; init; }
        public TypeCounts Counts { get; init; }
        public long Outstanding { get; init; }
        public long PeakOutstanding { get; init; }
        public long Trimmed { get; init; }
        public long Dropped { get; init; }
        public int ConsecutiveFailures { get; init; }
        public string Status { get; init; }
        public DateTime LastAccessUtc { get; init; }
        public string LastAccessType { get; init; }
    }

    /// <summary>Everything a report says, read at one moment.</summary>
    private sealed record ReportSnapshot(
        List<PoolSnapshot> Pools,
        List<PoolSnapshot> Unhealthy,
        Totals Totals,
        long NetObjects,
        TimeSpan Uptime,
        DateTime StartTime,
        int PeakPoolCount,
        long LastHealthCheckTicks,
        long? TotalLeaked)
    {
        public double Throughput => this.Uptime.TotalSeconds > 0 ? this.Totals.Counts.Gets / this.Uptime.TotalSeconds : 0;

        public double CreationRate => this.Uptime.TotalSeconds > 0 ? this.Totals.Created / this.Uptime.TotalSeconds : 0;
    }
}
