// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using Nalix.Observability.Internal;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies the figures of the process derived between two samples, through the recorder. It runs alone, as the
/// pauses and the CPU time are those of the whole process.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryProcessRateTests : IDisposable
{
    private readonly TempHistoryDirectory _directory = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Sample_AfterForcedCollections_DerivesTheShareOfTimePaused()
    {
        using HistoryRecorder recorder = _directory.CreateRecorder();
        List<byte[]> live = [.. Enumerable.Range(0, 20_000).Select(_ => new byte[1_000])];

        TimeSpan outerStart = GC.GetTotalPauseDuration();
        long first = this.Sample(recorder, HistoryTestSupport.Day);
        TimeSpan innerStart = GC.GetTotalPauseDuration();
        for (int i = 0; i < 5; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        }

        TimeSpan innerEnd = GC.GetTotalPauseDuration();
        long second = this.Sample(recorder, HistoryTestSupport.Day + 1_000);
        TimeSpan outerEnd = GC.GetTotalPauseDuration();
        GC.KeepAlive(live);

        double percent = Query(recorder, "Process.GcPausePercent");
        double interval = second - first;
        double lowest = Math.Clamp(((innerEnd - innerStart).TotalMilliseconds - 1) / interval * 100, 0, 100);
        double highest = Math.Clamp(((outerEnd - outerStart).TotalMilliseconds + 1) / interval * 100, 0, 100);
        Assert.InRange(percent, lowest - 0.001, highest + 0.001);
        Assert.True(percent > 0);
    }

    [Fact]
    public void Sample_WhenNothingWasCollected_DerivesNoPause()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            using TempHistoryDirectory directory = new();
            using HistoryRecorder recorder = directory.CreateRecorder();

            int collections = GC.CollectionCount(0);
            _ = this.Sample(recorder, HistoryTestSupport.Day);
            _ = this.Sample(recorder, HistoryTestSupport.Day + 1_000);
            if (GC.CollectionCount(0) != collections)
            {
                continue;
            }

            Assert.Equal(0, Query(recorder, "Process.GcPausePercent"));
            return;
        }

        Assert.Fail("A collection ran in every attempt.");
    }

    [Fact]
    public void Sample_AfterBurningACore_RelatesTheCpuTimeToTheLimit()
    {
        using HistoryRecorder recorder = _directory.CreateRecorder();
        double cores = CpuLimit.OfThisProcess().Cores;
        TimeSpan burn = TimeSpan.FromMilliseconds(500);

        TimeSpan outerStart = System.Environment.CpuUsage.TotalTime;
        long first = this.Sample(recorder, HistoryTestSupport.Day);
        TimeSpan innerStart = System.Environment.CpuUsage.TotalTime;
        while (System.Environment.CpuUsage.TotalTime - innerStart < burn)
        {
            Thread.SpinWait(10_000);
        }

        TimeSpan innerEnd = System.Environment.CpuUsage.TotalTime;
        long second = this.Sample(recorder, HistoryTestSupport.Day + 1_000);
        TimeSpan outerEnd = System.Environment.CpuUsage.TotalTime;

        double percent = Query(recorder, "Process.CpuPercent");
        double available = (second - first) * cores;
        double lowest = Math.Clamp(((innerEnd - innerStart).TotalMilliseconds - 1) / available * 100, 0, 100);
        double highest = Math.Clamp(((outerEnd - outerStart).TotalMilliseconds + 1) / available * 100, 0, 100);
        Assert.InRange(percent, lowest - 0.001, highest + 0.001);
    }

    private long Sample(HistoryRecorder recorder, long unixMs)
    {
        // Two samples within one millisecond have no interval to derive anything from.
        long monotonicMs = _clock.ElapsedMilliseconds;
        _ = SpinWait.SpinUntil(() => _clock.ElapsedMilliseconds > monotonicMs, TimeSpan.FromSeconds(5));
        monotonicMs = _clock.ElapsedMilliseconds;
        recorder.Sample(unixMs, monotonicMs);
        return monotonicMs;
    }

    private static double Query(HistoryRecorder recorder, string metric)
        => HistoryTestSupport.Query(recorder, HistoryTestSupport.Day, HistoryTestSupport.Day + 1_999, 1, metric).Maximum[0]!.Value;
}
