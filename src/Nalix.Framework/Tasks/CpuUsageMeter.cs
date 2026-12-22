// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nalix.Framework.Tasks;

/// <summary>
/// Measures the CPU usage of this process between two calls, normalized over all cores.
/// </summary>
internal sealed class CpuUsageMeter
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    private long _lastWallClockMs;
    private long _lastProcessorTimeMs;
    private volatile bool _warmupDone;

    /// <summary>
    /// Takes the baseline the first measurement is compared with and restarts the warmup check.
    /// </summary>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void Initialize()
    {
        using Process proc = Process.GetCurrentProcess();
        Volatile.Write(ref _lastProcessorTimeMs, (long)proc.TotalProcessorTime.TotalMilliseconds);
        Volatile.Write(ref _lastWallClockMs, _stopwatch.ElapsedMilliseconds);
        _warmupDone = false;
    }

    /// <summary>
    /// Measures the CPU used since the previous call.
    /// </summary>
    /// <param name="warmupDuration">How long after construction the meter reports 0.</param>
    /// <returns>The usage in percent of all cores, from 0 to 100; 0 during warmup.</returns>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    internal double MeasurePercent(TimeSpan warmupDuration)
    {
        long currentWallMs = _stopwatch.ElapsedMilliseconds;

        // Warmup: trong 60 giây đầu, bỏ qua và KHÔNG cập nhật baseline
        // Điều này để lần đo sau warmup tính delta đúng kể từ lúc baseline được init
        if (!_warmupDone)
        {
            if (currentWallMs < warmupDuration.TotalMilliseconds)
            {
                return 0.0;
            }

            // Đánh dấu đã xong warmup, cập nhật baseline một lần ngay lúc này
            using Process proc0 = Process.GetCurrentProcess();
            proc0.Refresh();
            Volatile.Write(ref _lastProcessorTimeMs, (long)proc0.TotalProcessorTime.TotalMilliseconds);
            Volatile.Write(ref _lastWallClockMs, currentWallMs);
            _warmupDone = true;
            return 0.0;
        }

        using Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        long currentCpuMs = (long)proc.TotalProcessorTime.TotalMilliseconds;

        long prevWallMs = Volatile.Read(ref _lastWallClockMs);
        long prevCpuMs = Volatile.Read(ref _lastProcessorTimeMs);

        long wallDelta = currentWallMs - prevWallMs;
        long cpuDelta = currentCpuMs - prevCpuMs;

        // Cập nhật baseline cho lần đo tiếp theo
        Volatile.Write(ref _lastWallClockMs, currentWallMs);
        Volatile.Write(ref _lastProcessorTimeMs, currentCpuMs);

        // Tránh chia cho 0 hoặc delta âm (clock skew, process refresh lag)
        if (wallDelta <= 0 || cpuDelta < 0)
        {
            return 0.0;
        }

        double processorCount = System.Environment.ProcessorCount;

        // cpuDelta / wallDelta / processorCount produces a normalized [0, 100]% value across all cores.
        double cpuUsagePercent = cpuDelta / (double)wallDelta / processorCount * 100.0;

        return Math.Min(cpuUsagePercent, 100.0);
    }
}
