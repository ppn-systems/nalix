// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Environment.Memory;
using Nalix.Framework;
using Nalix.Observability.Contracts;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies through the recorder that what is no longer measured is answered as unknown, and that rates do not
/// depend on the wall clock.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryRecorderRegressionTests : IDisposable
{
    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();
    private readonly FakeReportable _report = new();

    public HistoryRecorderRegressionTests() => _report.Fields.Clear();

    public void Dispose()
    {
        _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.Sessions);
        _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.Buffers);
        _directory.Dispose();
    }

    [Fact]
    public void Sample_AfterRestart_LeavesCpuPercentUnknownUntilItCanBeComputed()
    {
        long morning = s_day + (10 * 3_600_000L);
        long afternoon = s_day + (14 * 3_600_000L);
        using (HistoryRecorder first = _directory.CreateRecorder())
        {
            first.Sample(morning, 0);
            first.Sample(morning + 10_000, 10_000);
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        recorder.Sample(afternoon, 0);

        Assert.NotNull(HistoryTestSupport.Query(recorder, morning + 10_000, morning + 10_999, 1, "Process.CpuPercent").Maximum[0]);
        Assert.Null(HistoryTestSupport.Query(recorder, afternoon, afternoon + 999, 1, "Process.CpuPercent").Maximum[0]);

        recorder.Sample(afternoon + 10_000, 10_000);

        Assert.NotNull(HistoryTestSupport.Query(recorder, afternoon + 10_000, afternoon + 10_999, 1, "Process.CpuPercent").Maximum[0]);
    }

    [Fact]
    public void Sample_WhenAReportStopsBeingRegistered_AnswersUnknownUntilItIsBack()
    {
        _report.Fields["Active"] = 5;
        using HistoryRecorder recorder = _directory.CreateRecorder(targets: RuntimeObservationTargets.SESSIONS);

        double?[] values = this.SAMPLE_OFF_AND_ON(
            recorder,
            () => ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.Sessions, _report),
            () => _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.Sessions));

        Assert.Equal([5d, null, null, 5d], values);
    }

    [Fact]
    public void Sample_WhenAReportThrows_AnswersUnknownUntilItRecovers()
    {
        _report.Fields["Active"] = 5;
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.Sessions, _report);
        using HistoryRecorder recorder = _directory.CreateRecorder(targets: RuntimeObservationTargets.SESSIONS);

        double?[] values = this.SAMPLE_OFF_AND_ON(recorder, () => _report.Throws = false, () => _report.Throws = true);

        Assert.Equal([5d, null, null, 5d], values);
    }

    [Fact]
    public void Sample_WhenAFieldTurnsIntoNull_AnswersUnknownUntilItIsMeasuredAgain()
    {
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.Sessions, _report);
        using HistoryRecorder recorder = _directory.CreateRecorder(targets: RuntimeObservationTargets.SESSIONS);

        double?[] values = this.SAMPLE_OFF_AND_ON(recorder, () => _report.Fields["Active"] = 5, () => _report.Fields["Active"] = null);

        Assert.Equal([5d, null, null, 5d], values);
    }

    [Fact]
    public void Sample_WhenFieldNameEndsInTicks_DoesNotRecordIt()
    {
        _report.Fields["Active"] = 5;
        _report.Fields["LastHealthCheckTicks"] = 6.4e17;
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.Sessions, _report);
        using HistoryRecorder recorder = _directory.CreateRecorder(targets: RuntimeObservationTargets.SESSIONS);

        recorder.Sample(s_day, 0);
        using BufferLease lease = HistoryQuery.Catalog(recorder, s_day, s_day + 999);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);

        Assert.Equal(["Sessions.Active"], json.RootElement.GetProperty("metrics").EnumerateArray().Select(m => m.GetString()!));
    }

    [Theory]
    [InlineData(-5_000)]
    [InlineData(30_000)]
    public void Sample_WhenWallClockJumps_KeepsRatesRight(int jump)
    {
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.Buffers, _report);
        using HistoryRecorder recorder = _directory.CreateRecorder(targets: RuntimeObservationTargets.BUFFERS);

        _report.Fields["RentCount"] = 1_000;
        recorder.Sample(s_day + 100_000, 0);
        _report.Fields["RentCount"] = 2_000;
        recorder.Sample(s_day + 110_000 + jump, 10_000);

        Assert.Equal(100d, HistoryTestSupport.Query(recorder, s_day, s_day + 200_000, 1, "Buffers.RentsPerSecond").Maximum[0]);
    }

    // Four ticks 10 s apart: on, off, off and unchanged, on again with the same value.
    private double?[] SAMPLE_OFF_AND_ON(HistoryRecorder recorder, Action on, Action off)
    {
        Action[] steps = [on, off, static () => { }, on];
        for (int i = 0; i < steps.Length; i++)
        {
            steps[i]();
            recorder.Sample(s_day + (i * 10_000), i * 10_000);
        }

        return HistoryTestSupport.Query(recorder, s_day, s_day + 39_999, 4, "Sessions.Active").Average;
    }
}
