// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime;

namespace Nalix.Observability.Internal;

/// <summary>
/// The figures of one report, taken once, so the text and the JSON form say the same.
/// </summary>
internal readonly record struct ProcessSnapshot
{
    public double CpuLimitCores { get; init; }

    public long UptimeMs { get; init; }

    public TimeSpan CpuTime { get; init; }

    public TimeSpan UserCpuTime { get; init; }

    public TimeSpan KernelCpuTime { get; init; }

    public long WorkingSetBytes { get; init; }

    public long ManagedHeapBytes { get; init; }

    public LastCollection? Gc { get; init; }

    public long HighMemoryLoadBytes { get; init; }

    public long GcHeapLimitBytes { get; init; }

    public long TotalAllocatedBytes { get; init; }

    public TimeSpan GcTotalPause { get; init; }

    public int Gen0Collections { get; init; }

    public int Gen1Collections { get; init; }

    public int Gen2Collections { get; init; }

    public string LatencyMode { get; init; }

    public int ThreadPoolThreads { get; init; }

    public int ThreadPoolMinThreads { get; init; }

    public int ThreadPoolMaxThreads { get; init; }

    public int ThreadPoolBusyThreads { get; init; }

    public long ThreadPoolPendingItems { get; init; }

    public long ThreadPoolCompletedItems { get; init; }

    public long? ThreadPoolDelayMs { get; init; }

    public long LockContentions { get; init; }

    public long ActiveTimers { get; init; }

    public long ExceptionCount { get; init; }

    public static ProcessSnapshot Take(CpuLimit cpu, ThreadPoolProbe probe, ProcessStart start)
    {
        GCMemoryInfo gc = GC.GetGCMemoryInfo();
        System.Environment.ProcessCpuUsage usage = System.Environment.CpuUsage;
        ThreadPool.GetMinThreads(out int minThreads, out _);
        ThreadPool.GetMaxThreads(out int maxThreads, out _);
        ThreadPool.GetAvailableThreads(out int availableThreads, out _);

        return new ProcessSnapshot
        {
            CpuLimitCores = cpu.Cores,
            UptimeMs = start.UptimeMs,
            CpuTime = usage.TotalTime,
            UserCpuTime = usage.UserTime,
            KernelCpuTime = usage.PrivilegedTime,
            WorkingSetBytes = System.Environment.WorkingSet,
            ManagedHeapBytes = Math.Max(0L, GC.GetTotalMemory(forceFullCollection: false)),
            Gc = LastCollection.From(gc),
            HighMemoryLoadBytes = gc.HighMemoryLoadThresholdBytes,
            GcHeapLimitBytes = gc.TotalAvailableMemoryBytes,
            TotalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: false),
            GcTotalPause = GC.GetTotalPauseDuration(),
            Gen0Collections = GC.CollectionCount(0),
            Gen1Collections = GC.CollectionCount(1),
            Gen2Collections = GC.CollectionCount(2),
            LatencyMode = NAME_OF(GCSettings.LatencyMode),
            ThreadPoolThreads = ThreadPool.ThreadCount,
            ThreadPoolMinThreads = minThreads,
            ThreadPoolMaxThreads = maxThreads,
            ThreadPoolBusyThreads = maxThreads - availableThreads,
            ThreadPoolPendingItems = ThreadPool.PendingWorkItemCount,
            ThreadPoolCompletedItems = ThreadPool.CompletedWorkItemCount,
            LockContentions = Monitor.LockContentionCount,
            ActiveTimers = Timer.ActiveCount,
            ExceptionCount = ExceptionCounter.Count,

            // Last, so that the report's own work is not part of what the probe waits for.
            ThreadPoolDelayMs = probe.Sample(),
        };
    }

    // Constant strings: formatting the enum would allocate on every report.
    private static string NAME_OF(GCLatencyMode mode) => mode switch
    {
        GCLatencyMode.Batch => nameof(GCLatencyMode.Batch),
        GCLatencyMode.Interactive => nameof(GCLatencyMode.Interactive),
        GCLatencyMode.LowLatency => nameof(GCLatencyMode.LowLatency),
        GCLatencyMode.SustainedLowLatency => nameof(GCLatencyMode.SustainedLowLatency),
        GCLatencyMode.NoGCRegion => nameof(GCLatencyMode.NoGCRegion),
        _ => "Unknown",
    };
}
