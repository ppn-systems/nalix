// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions;

namespace Nalix.Observability.Internal;

/// <summary>
/// Reports process-wide figures: CPU, memory, GC, thread pool, exceptions and which application this is.
/// </summary>
/// <remarks>
/// Counters are cumulative where the runtime exposes them that way (CPU time, allocations, collections);
/// clients derive rates from two consecutive samples, which keeps the server stateless.
/// </remarks>
internal sealed class ProcessReport : IReportable
{
    public static readonly ProcessReport Instance = new(CpuLimit.OfThisProcess(), ThreadPoolProbe.OfTheThreadPool(), ProcessStart.OfThisProcess());

    private readonly CpuLimit _cpu;
    private readonly ThreadPoolProbe _probe;
    private readonly ProcessStart _start;

    internal ProcessReport(CpuLimit cpu, ThreadPoolProbe probe, ProcessStart start)
    {
        _cpu = cpu;
        _probe = probe;
        _start = start;
    }

    public string GenerateReport() => Format(ProcessSnapshot.Take(_cpu, _probe, _start), _start.StartedAt, ProcessIdentity.Current);

    public void WriteReportData(Utf8JsonWriter writer)
        => Write(writer, ProcessSnapshot.Take(_cpu, _probe, _start), _start.StartedAt, ProcessIdentity.Current);

    internal static string Format(in ProcessSnapshot s, string startedAt, in ProcessIdentity identity)
    {
        LastCollection? gc = s.Gc;

        StringBuilder sb = new(2048);
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] Process Status:");
        LINE(sb, "Application", $"{identity.AppName ?? "-"} {identity.AppVersion ?? "-"}");
        LINE(sb, "Nalix", identity.NalixVersion ?? "-");
        LINE(sb, "Runtime", RuntimeInformation.FrameworkDescription);
        LINE(sb, "OS", RuntimeInformation.OSDescription);
        LINE(sb, "Processors", $"{System.Environment.ProcessorCount}");
        LINE(sb, "CPU Limit (cores)", string.Create(CultureInfo.InvariantCulture, $"{s.CpuLimitCores:0.##}"));
        LINE(sb, "Started At", startedAt);
        LINE(sb, "Uptime (ms)", $"{s.UptimeMs}");
        LINE(sb, "CPU Time (ms)",
            $"{(long)s.CpuTime.TotalMilliseconds} (user={(long)s.UserCpuTime.TotalMilliseconds}, kernel={(long)s.KernelCpuTime.TotalMilliseconds})");
        LINE(sb, "Working Set (bytes)", BYTES(s.WorkingSetBytes));
        LINE(sb, "Managed Heap (bytes)", BYTES(s.ManagedHeapBytes));
        LINE(sb, "GC Heap Size (bytes)", BYTES(gc?.HeapSizeBytes));
        LINE(sb, "GC Committed (bytes)", BYTES(gc?.CommittedBytes));
        LINE(sb, "GC Fragmented (bytes)", BYTES(gc?.FragmentedBytes));
        LINE(sb, "GC Generations (bytes)",
            $"Gen0={BYTES(gc?.Gen0SizeBytes)} | Gen1={BYTES(gc?.Gen1SizeBytes)} | Gen2={BYTES(gc?.Gen2SizeBytes)} | " +
            $"LOH={BYTES(gc?.LohSizeBytes)} | POH={BYTES(gc?.PohSizeBytes)}");
        LINE(sb, "Memory Load (bytes)", $"{BYTES(gc?.MemoryLoadBytes)} (high={BYTES(s.HighMemoryLoadBytes)})");
        LINE(sb, "GC Heap Limit (bytes)", BYTES(s.GcHeapLimitBytes));
        LINE(sb, "Allocated (bytes)", BYTES(s.TotalAllocatedBytes));
        LINE(sb, "GC Pause (%)", gc is { } g ? string.Create(CultureInfo.InvariantCulture, $"{g.PauseTimePercent:F2}% since start") : "-");
        string lastPause = gc is { } p ? p.PauseMs.ToString("F2", CultureInfo.InvariantCulture) : "-";
        LINE(sb, "GC Pause (ms)", $"total={(long)s.GcTotalPause.TotalMilliseconds} | last={lastPause}");
        LINE(sb, "GC Collections", $"Gen0={s.Gen0Collections} | Gen1={s.Gen1Collections} | Gen2={s.Gen2Collections}");
        LINE(sb, "GC Objects", $"pinned={COUNT(gc?.PinnedObjects)} | finalization pending={COUNT(gc?.FinalizationPending)}");
        LINE(sb, "GC Settings", $"server={identity.ServerGc} | latency={s.LatencyMode}");
        LINE(sb, "ThreadPool Threads", $"{s.ThreadPoolThreads} (pending={s.ThreadPoolPendingItems})");
        LINE(sb, "ThreadPool Workers", $"busy={s.ThreadPoolBusyThreads} | min={s.ThreadPoolMinThreads} | max={s.ThreadPoolMaxThreads}");
        LINE(sb, "ThreadPool Completed", $"{s.ThreadPoolCompletedItems}");
        LINE(sb, "ThreadPool Delay (ms)", COUNT(s.ThreadPoolDelayMs));
        LINE(sb, "Exceptions", $"{s.ExceptionCount}");
        LINE(sb, "Lock Contentions", $"{s.LockContentions}");
        LINE(sb, "Active Timers", $"{s.ActiveTimers}");
        return sb.ToString();
    }

    internal static void Write(Utf8JsonWriter writer, in ProcessSnapshot s, string startedAt, in ProcessIdentity identity)
    {
        LastCollection? gc = s.Gc;

        writer.WriteStartObject();
        writer.WriteString("Runtime", RuntimeInformation.FrameworkDescription);
        writer.WriteString("Os", RuntimeInformation.OSDescription);
        writer.WriteString("AppName", identity.AppName);
        writer.WriteString("AppVersion", identity.AppVersion);
        writer.WriteString("NalixVersion", identity.NalixVersion);
        writer.WriteString("StartedAt", startedAt);
        writer.WriteNumber("ProcessorCount", System.Environment.ProcessorCount);
        writer.WriteNumber("CpuLimitCores", s.CpuLimitCores);
        writer.WriteNumber("UptimeMs", s.UptimeMs);
        writer.WriteNumber("CpuTimeMs", (long)s.CpuTime.TotalMilliseconds);
        writer.WriteNumber("UserCpuTimeMs", (long)s.UserCpuTime.TotalMilliseconds);
        writer.WriteNumber("KernelCpuTimeMs", (long)s.KernelCpuTime.TotalMilliseconds);
        writer.WriteNumber("WorkingSetBytes", s.WorkingSetBytes);
        writer.WriteNumber("ManagedHeapBytes", s.ManagedHeapBytes);
        NUMBER(writer, "HeapSizeBytes", gc?.HeapSizeBytes);
        NUMBER(writer, "CommittedBytes", gc?.CommittedBytes);
        NUMBER(writer, "FragmentedBytes", gc?.FragmentedBytes);
        NUMBER(writer, "Gen0SizeBytes", gc?.Gen0SizeBytes);
        NUMBER(writer, "Gen1SizeBytes", gc?.Gen1SizeBytes);
        NUMBER(writer, "Gen2SizeBytes", gc?.Gen2SizeBytes);
        NUMBER(writer, "LohSizeBytes", gc?.LohSizeBytes);
        NUMBER(writer, "PohSizeBytes", gc?.PohSizeBytes);
        NUMBER(writer, "MemoryLoadBytes", gc?.MemoryLoadBytes);
        writer.WriteNumber("HighMemoryLoadBytes", s.HighMemoryLoadBytes);
        writer.WriteNumber("GcHeapLimitBytes", s.GcHeapLimitBytes);
        writer.WriteNumber("TotalAllocatedBytes", s.TotalAllocatedBytes);
        NUMBER(writer, "GcPauseTimePercent", gc?.PauseTimePercent);
        writer.WriteNumber("GcTotalPauseMs", (long)s.GcTotalPause.TotalMilliseconds);
        NUMBER(writer, "LastGcPauseMs", gc?.PauseMs);
        writer.WriteNumber("Gen0Collections", s.Gen0Collections);
        writer.WriteNumber("Gen1Collections", s.Gen1Collections);
        writer.WriteNumber("Gen2Collections", s.Gen2Collections);
        NUMBER(writer, "PinnedObjects", gc?.PinnedObjects);
        NUMBER(writer, "FinalizationPending", gc?.FinalizationPending);
        writer.WriteBoolean("ServerGc", identity.ServerGc);
        writer.WriteString("LatencyMode", s.LatencyMode);
        writer.WriteNumber("ThreadPoolThreads", s.ThreadPoolThreads);
        writer.WriteNumber("ThreadPoolMinThreads", s.ThreadPoolMinThreads);
        writer.WriteNumber("ThreadPoolMaxThreads", s.ThreadPoolMaxThreads);
        writer.WriteNumber("ThreadPoolBusyThreads", s.ThreadPoolBusyThreads);
        writer.WriteNumber("ThreadPoolPendingItems", s.ThreadPoolPendingItems);
        writer.WriteNumber("ThreadPoolCompletedItems", s.ThreadPoolCompletedItems);
        NUMBER(writer, "ThreadPoolDelayMs", s.ThreadPoolDelayMs);
        writer.WriteNumber("ExceptionCount", s.ExceptionCount);
        writer.WriteNumber("LockContentions", s.LockContentions);
        writer.WriteNumber("ActiveTimers", s.ActiveTimers);
        writer.WriteEndObject();
    }

    private static void LINE(StringBuilder sb, string label, string value)
        => _ = sb.AppendLine(CultureInfo.InvariantCulture, $"{label,-22}: {value}");

    private static string BYTES(long? value) => value?.ToString("N0", CultureInfo.InvariantCulture) ?? "-";

    private static string COUNT(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";

    // A figure that has not been measured is null, never zero.
    private static void NUMBER(Utf8JsonWriter writer, string name, long? value)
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

    private static void NUMBER(Utf8JsonWriter writer, string name, double? value)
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
