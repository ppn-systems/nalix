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
        PoolReport report = PoolReport.Take(this);
        report.AppendOverview(sb);

        // Suspicious Objects Section
        if (_config.EnableDiagnostics)
        {
            this.AppendSuspiciousObjects(sb);
        }

        report.AppendUnhealthy(sb);
        return sb.ToString();
    }

    /// <inheritdoc/>
    public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        PoolReport.Take(this).WriteTo(writer);
    }

    // Sentinels exist only with diagnostics: without one ever created, nothing was measured.
    private long? MeasuredLeaks
        => _config.EnableDiagnostics || Volatile.Read(ref _sentinelCreated) ? PoolSentinel.TotalLeaked : null;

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
    private readonly record struct PoolRow
    {
        public Type Type { get; init; }
        public PoolMetrics? Metrics { get; init; }
        public int Available { get; init; }
        public int MaxCapacity { get; init; }
        public bool IsActive { get; init; }
        public TypeCounts Counts { get; init; }
        public PoolHealth Health { get; init; }
        public long Outstanding { get; init; }
        public long PeakOutstanding { get; init; }
        public long Trimmed { get; init; }
        public long Dropped { get; init; }
        public DateTime LastAccessUtc { get; init; }
        public string LastAccessType { get; init; }
    }

    /// <summary>
    /// Everything a report says, read at one moment, and how it is written as text and as JSON. Every per-type count
    /// is read once, so the totals, rates, lists and rows agree however much traffic runs meanwhile.
    /// </summary>
    private sealed record PoolReport(
        ObjectPoolManager Manager,
        List<PoolRow> Pools,
        List<PoolRow> Unhealthy,
        PoolTotals Totals,
        long NetObjects,
        TimeSpan Uptime,
        DateTime StartTime,
        int PeakPoolCount,
        long LastHealthCheckTicks,
        long? TotalLeaked)
    {
        private double Throughput => this.Uptime.TotalSeconds > 0 ? this.Totals.Counts.Gets / this.Uptime.TotalSeconds : 0;

        private double CreationRate => this.Uptime.TotalSeconds > 0 ? this.Totals.Created / this.Uptime.TotalSeconds : 0;

        public static PoolReport Take(ObjectPoolManager manager)
        {
            List<PoolRow> pools = new(manager._poolDict.Count);
            List<PoolRow> unhealthy = [];
            PoolTotals sum = default;
            long netObjects = 0;

            // The dictionary itself, not Values (see SumOverTypes). A pool gets its metrics after it is added here,
            // so every counted type has a row.
            foreach (KeyValuePair<Type, ObjectPool> kvp in manager._poolDict)
            {
                (int available, int maxCapacity, bool isActive) = kvp.Value.GetPoolStats(kvp.Key);
                PoolRow row = new()
                {
                    Type = kvp.Key,
                    Available = available,
                    MaxCapacity = maxCapacity,
                    IsActive = isActive,
                    LastAccessType = "None",
                };

                if (manager._metricsDict.TryGetValue(kvp.Key, out PoolMetrics? metrics))
                {
                    TypeCounts counts = metrics.ReadCounts();
                    long outstanding = metrics.OutstandingOf(counts);
                    metrics.ObserveActivity(counts);
                    metrics.RaisePeak(outstanding);

                    row = row with
                    {
                        Metrics = metrics,
                        Counts = counts,
                        Health = metrics.Health,
                        Outstanding = outstanding,
                        PeakOutstanding = Interlocked.Read(ref metrics.PeakOutstanding),
                        Trimmed = Interlocked.Read(ref metrics.TrimCount),
                        Dropped = Interlocked.Read(ref metrics.TotalDropped),
                        LastAccessUtc = metrics.LastAccessUtc,
                        LastAccessType = metrics.LastAccessType ?? "None",
                    };

                    sum = sum.Plus(PoolTotals.Of(metrics, counts));
                    netObjects += outstanding;
                }

                pools.Add(row);
            }

            pools.Sort(static (a, b) => string.CompareOrdinal(a.Type.Name, b.Type.Name));
            foreach (PoolRow row in pools)
            {
                if (row.Health.IsUnhealthy)
                {
                    unhealthy.Add(row);
                }
            }

            return new PoolReport(
                manager,
                pools,
                unhealthy,
                manager.SinceReset(sum),
                netObjects,
                manager.Uptime,
                manager._startTime,
                Math.Max(Volatile.Read(ref manager._peakPoolCount), pools.Count),
                Interlocked.Read(ref manager._lastHealthCheckUtc),
                manager.MeasuredLeaks);
        }

        /// <summary>Writes the text report up to the end of the pool table.</summary>
        public void AppendOverview(StringBuilder sb)
        {
            // Header
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] ObjectPoolManager Status:");
            _ = sb.AppendLine();

            // Overall Statistics
            string lastCheck = this.LastHealthCheckTicks == 0
                ? "never"
                : new DateTime(this.LastHealthCheckTicks, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

            _ = sb.AppendLine("======================================================================");
            _ = sb.AppendLine("Overall Statistics");
            _ = sb.AppendLine("======================================================================");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Last Heal              : {lastCheck}");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Uptime                 : {this.Uptime.TotalHours:F2} hours ({this.Uptime.TotalSeconds:F0}s)");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Pools            : {this.Pools.Count} (Peak: {this.PeakPoolCount})");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Unhealthy Pools        : {this.Unhealthy.Count}");
            _ = sb.AppendLine();

            // Operation Statistics
            TypeCounts totals = this.Totals.Counts;
            _ = sb.AppendLine("Operation Statistics:");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Get Operations   : {totals.Gets:N0}");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Return Operations: {totals.Returns:N0}");
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Net Objects            : {this.NetObjects:N0}");

            if (this.Uptime.TotalSeconds > 0)
            {
                _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Throughput             : {this.Throughput:F1} ops/s");
                _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Creation Rate          : {this.CreationRate:F1} objects/s");
            }

            if (this.TotalLeaked is not long leaked)
            {
                _ = sb.AppendLine("GC Leak Detected       : leak detection is off (needs EnableDiagnostics)");
            }
            else if (this.Manager._config.EnableLeakDetection)
            {
                _ = sb.AppendLine(CultureInfo.InvariantCulture, $"GC Leak Detected       : {leaked:N0} objects");
            }
            _ = sb.AppendLine();

            // Cache Performance
            _ = sb.AppendLine("Cache Performance:");
            if (totals.Gets > 0)
            {
                double hitRate = totals.HitRate;
                double missRate = totals.MissRate;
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
            _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Default Max s_pool Size: {this.Manager._defaultMaxPoolSize}");
            _ = sb.AppendLine();

            // Pool Details
            _ = sb.AppendLine("========================================================================================================================");
            _ = sb.AppendLine("Object Details (Dashboard):");
            _ = sb.AppendLine("========================================================================================================================");
            _ = sb.AppendLine("TYPE                         | STORAGE (A/M)     | USAGE (O/P)       | TRAFFIC (G/R)     | FALLBACK | TRIMMED | HIT%   | STATUS");
            _ = sb.AppendLine("-----------------------------+-------------------+-------------------+-------------------+----------+---------+--------+-------");

            foreach (PoolRow row in this.Pools)
            {
                string typeName = ReportExtensions.FormatTypeName(row.Type.Name, 28);
                string status = row.Health.IsUnhealthy ? "⚠ FAIL" : row.Health.Status(row.Counts.Gets, row.Counts.Misses);

                string storage = ReportExtensions.FormatGroup(row.Available, row.MaxCapacity, compact: true);
                string usage = ReportExtensions.FormatGroup(row.Outstanding, row.PeakOutstanding, compact: true);
                string traffic = ReportExtensions.FormatGroup(row.Counts.Gets, row.Counts.Returns, compact: true);
                double hitPercent = row.Counts.HitRate;

                _ = sb.AppendLine(CultureInfo.InvariantCulture, $"{typeName} | {storage,-17} | {usage,-17} | {traffic,-17} | {row.Counts.Misses.FormatCompact(),-8} | {row.Trimmed.FormatCompact(),-7} | {hitPercent,5:F1}% | {status}");

                if (this.Manager._config.EnableDiagnostics && row.Metrics is { } metrics && metrics.AverageLifetimeMs is double avgMs)
                {
                    double maxMs = metrics.MaxLifetimeTicks / (double)Stopwatch.Frequency * 1000.0;
                    double p95Ms = this.Manager.CALCULATE_P95(metrics);
                    _ = sb.AppendLine(CultureInfo.InvariantCulture, $"                             | Lifetime (ms): Avg={avgMs:F2}, p95={p95Ms:F2}, Max={maxMs:F2}");
                }
            }

            _ = sb.AppendLine("----------------------------------------------------------------------------------------------------------");
            _ = sb.AppendLine();
        }

        public void AppendUnhealthy(StringBuilder sb)
        {
            // Pool Health Details
            if (this.Unhealthy.Count > 0)
            {
                _ = sb.AppendLine("Unhealthy Pools:");
                _ = sb.AppendLine("----------------------------------------------------------------------");
                _ = sb.AppendLine("TYPE                     | Consecutive Failures | Last Access");
                _ = sb.AppendLine("-------------------------+----------------------+---------------------");

                foreach (PoolRow row in this.Unhealthy)
                {
                    string typeName = row.Type.Name.Length > 24
                        ? $"{row.Type.Name.AsSpan(0, 21)}..."
                        : row.Type.Name.PadRight(24);

                    _ = sb.AppendLine(CultureInfo.InvariantCulture, $"{typeName} | {row.Health.ConsecutiveFailures,20} | {row.LastAccessUtc:HH:mm:ss}");
                }

                _ = sb.AppendLine("----------------------------------------------------------------------");
                _ = sb.AppendLine();
            }
        }

        public void WriteTo(System.Text.Json.Utf8JsonWriter writer)
        {
            TypeCounts totals = this.Totals.Counts;

            writer.WriteStartObject();
            writer.WriteString("UtcNow", DateTime.UtcNow);
            writer.WriteNumber("UptimeSeconds", this.Uptime.TotalSeconds);
            writer.WriteNumber(nameof(ObjectPoolManager.PoolCount), this.Pools.Count);
            writer.WriteNumber(nameof(ObjectPoolManager.PeakPoolCount), this.PeakPoolCount);
            writer.WriteNumber(nameof(ObjectPoolManager.UnhealthyPoolCount), this.Unhealthy.Count);
            writer.WriteNumber("DefaultMaxPoolSize", this.Manager._defaultMaxPoolSize);
            writer.WriteString(nameof(this.StartTime), this.StartTime);
            WRITE_NUMBER_OR_NULL(writer, "LastHealthCheckTicks", this.LastHealthCheckTicks == 0 ? null : this.LastHealthCheckTicks);
            writer.WriteNumber(nameof(ObjectPoolManager.TotalGetOperations), totals.Gets);
            writer.WriteNumber(nameof(ObjectPoolManager.TotalReturnOperations), totals.Returns);
            writer.WriteNumber(nameof(ObjectPoolManager.TotalCacheHits), totals.Hits);
            writer.WriteNumber(nameof(ObjectPoolManager.TotalCacheMisses), totals.Misses);
            writer.WriteNumber("TotalCreated", this.Totals.Created);
            writer.WriteNumber("TotalDisposed", this.Totals.Disposed);
            WRITE_NUMBER_OR_NULL(writer, "TotalLeaked", this.TotalLeaked);
            writer.WriteNumber(nameof(ObjectPoolManager.CacheHitRate), totals.HitRate);
            writer.WriteNumber(nameof(this.Throughput), this.Throughput);
            writer.WriteNumber(nameof(this.CreationRate), this.CreationRate);
            writer.WriteNumber(nameof(this.NetObjects), this.NetObjects);

            writer.WriteStartArray(nameof(this.Pools));
            foreach (PoolRow row in this.Pools)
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
                    writer.WriteNumber("HitRate", row.Counts.HitRate);
                    writer.WriteString("LastAccessUtc", row.LastAccessUtc);
                    writer.WriteString("LastAccessType", row.LastAccessType);
                    writer.WriteNumber("Outstanding", row.Outstanding);
                    writer.WriteNumber("PeakOutstanding", row.PeakOutstanding);
                    writer.WriteNumber("ConsecutiveFailures", row.Health.ConsecutiveFailures);
                    writer.WriteString("Status", row.Health.Status(row.Counts.Gets, row.Counts.Misses));

                    if (this.Manager._config.EnableDiagnostics && row.Counts.Returns > 0)
                    {
                        // Null, not 0, when none of the returns had a sentinel to measure it with.
                        double? avgMs = metrics.AverageLifetimeMs;
                        bool measured = avgMs.HasValue;
                        WRITE_NUMBER_OR_NULL(writer, "LifetimeAvgMs", avgMs);
                        WRITE_NUMBER_OR_NULL(writer, "LifetimeP95Ms", measured ? this.Manager.CALCULATE_P95(metrics) : null);
                        WRITE_NUMBER_OR_NULL(writer, "LifetimeMaxMs", measured ? metrics.MaxLifetimeTicks / (double)Stopwatch.Frequency * 1000.0 : null);
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            if (this.Unhealthy.Count > 0)
            {
                writer.WriteStartArray("UnhealthyPools");
                foreach (PoolRow row in this.Unhealthy)
                {
                    writer.WriteStartObject();
                    writer.WriteString("Type", row.Type.FullName ?? row.Type.Name);
                    writer.WriteNumber("ConsecutiveFailures", row.Health.ConsecutiveFailures);
                    writer.WriteString("LastAccessUtc", row.LastAccessUtc);
                    writer.WriteNumber("Outstanding", row.Outstanding);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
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
    }
}
