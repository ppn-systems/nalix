// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Runtime.Internal.Statistics;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Statistics;

public sealed class DispatchStatisticsTests
{
    private const long Slow = 1_000_000;
    private const long Fast = 1_000;

    [Fact]
    public void Capture_AfterSlowExecutionsLeaveTheWindow_LowersThePercentiles()
    {
        ManualClock clock = new();
        DispatchStatistics statistics = new() { Clock = clock };
        HandlerStatistics handler = new(1, "Controller.Method");
        statistics.Track(handler);

        Record(handler, Slow, 100);
        DispatchStatisticsReport first = statistics.Capture();
        clock.Advance(TimeSpan.FromSeconds(61));
        DispatchStatisticsReport second = statistics.Capture();
        Record(handler, Fast, 100);
        clock.Advance(TimeSpan.FromSeconds(61));
        DispatchStatisticsReport third = statistics.Capture();

        Assert.InRange(first.P95Ticks!.Value, Slow * 3 / 4, Slow * 5 / 4);
        Assert.InRange(second.P95Ticks!.Value, Slow * 3 / 4, Slow * 5 / 4);
        Assert.InRange(third.P95Ticks!.Value, Fast * 3 / 4, Fast * 5 / 4);
        Assert.InRange(third.Handlers[0].P95Ticks!.Value, Fast * 3 / 4, Fast * 5 / 4);
        Assert.Equal(61, third.WindowSeconds, precision: 3);
        Assert.Equal(200, third.Handlers[0].TotalExecutions);
    }

    [Fact]
    public void Capture_WhenReadOften_KeepsTheWindowBetweenOneAndTwoRotations()
    {
        ManualClock clock = new();
        DispatchStatistics statistics = new() { Clock = clock };

        for (int second = 5; second <= 600; second += 5)
        {
            clock.Advance(TimeSpan.FromSeconds(5));

            double window = statistics.Capture().WindowSeconds;

            if (second >= 120)
            {
                Assert.InRange(window, 60, 120);
            }
        }
    }

    [Fact]
    public async Task Capture_FromTwoThreadsWhileRecording_ReportsEveryExecutionAtTheEnd()
    {
        DispatchStatistics statistics = new();
        HandlerStatistics handler = new(1, "Controller.Method");
        statistics.Track(handler);

        Task writer = Task.Run(() => Record(handler, Fast, 100_000));
        Task Read() => Task.Run(() =>
        {
            while (!writer.IsCompleted)
            {
                _ = statistics.Capture();
            }
        });

        await Task.WhenAll(writer, Read(), Read()).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(100_000, statistics.Capture().Handlers[0].TotalExecutions);
    }

    [Fact]
    public void Clock_WhenSet_StartsTheWindowAgain()
    {
        ManualClock clock = new();
        DispatchStatistics statistics = new() { Clock = clock };
        HandlerStatistics handler = new(1, "Controller.Method");
        statistics.Track(handler);
        Record(handler, Slow, 100);
        clock.Advance(TimeSpan.FromSeconds(61));
        _ = statistics.Capture();
        clock.Advance(TimeSpan.FromSeconds(61));
        _ = statistics.Capture();

        statistics.Clock = new ManualClock();
        DispatchStatisticsReport report = statistics.Capture();

        Assert.Equal(0, report.WindowSeconds);
        Assert.InRange(report.P50Ticks!.Value, Slow * 3 / 4, Slow * 5 / 4);
    }

    /// <summary>"Nothing ran" is not "it took no time": a reader must not average a zero into a history.</summary>
    [Fact]
    public void Capture_WhenNothingRanInTheWindow_HasNoPercentiles()
    {
        ManualClock clock = new();
        DispatchStatistics statistics = new() { Clock = clock };
        HandlerStatistics handler = new(1, "Controller.Method");
        statistics.Track(handler);
        Record(handler, Slow, 100);
        _ = statistics.Capture();
        clock.Advance(TimeSpan.FromSeconds(61));
        _ = statistics.Capture();
        clock.Advance(TimeSpan.FromSeconds(61));

        DispatchStatisticsReport report = statistics.Capture();

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            report.WritePipelineFields(writer);
            report.WriteHandlers(writer);
            writer.WriteEndObject();
        }

        using JsonDocument json = JsonDocument.Parse(stream.ToArray());
        JsonElement row = json.RootElement.GetProperty("Handlers")[0];
        foreach (string name in (string[])["P50TimeMs", "P95TimeMs", "P99TimeMs"])
        {
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty(name).ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty(name).ValueKind);
        }

        StringBuilder text = new();
        report.AppendPipelineLines(text);
        report.AppendHandlerTable(text);
        Assert.Contains("P50 Time (ms)        : -", text.ToString(), StringComparison.Ordinal);
        Assert.Contains("| -          | -          | -          |", text.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Every run takes the same time, so time of a run that is not counted yet puts the average above the maximum, and
    /// a counted run whose maximum is not written yet puts a percentile (the middle of its bucket) above it.
    /// </summary>
    [Fact]
    public void Capture_WhileRecording_NeverPutsAFigureAboveTheMaximum()
    {
        const long Ticks = 1 << 20;
        for (int round = 0; round < 200; round++)
        {
            DispatchStatistics statistics = new();
            HandlerStatistics handler = new(1, "Controller.Method");
            statistics.Track(handler);
            Thread[] writers = [new(() => Record(handler, Ticks, 500)), new(() => Record(handler, Ticks, 500))];
            foreach (Thread writer in writers)
            {
                writer.Start();
            }

            do
            {
                DispatchStatisticsReport report = statistics.Capture();
                statistics.ReadTotals(out _, out long executions, out long totalTicks, out long maxTicks);

                Assert.True(totalTicks <= executions * maxTicks, $"total {totalTicks}, runs {executions}, max {maxTicks}");
                Assert.False(report.P50Ticks > Ticks || report.P95Ticks > Ticks || report.P99Ticks > Ticks);
                foreach (HandlerReport row in report.Handlers)
                {
                    Assert.True(row.TotalTicks <= row.TotalExecutions * row.MaxTicks, row.ToString());
                    Assert.False(row.P50Ticks > row.MaxTicks || row.P95Ticks > row.MaxTicks || row.P99Ticks > row.MaxTicks, row.ToString());
                }
            }
            while (writers[0].IsAlive || writers[1].IsAlive);

            writers[0].Join();
            writers[1].Join();
        }
    }

    /// <summary>19 ticks over 10 runs average 1.9 ticks, which whole ticks would cut to 1.</summary>
    [Fact]
    public void Capture_AverageTime_KeepsFractionsOfATick()
    {
        DispatchStatistics statistics = new();
        HandlerStatistics handler = new(1, "Controller.Method");
        statistics.Track(handler);
        Record(handler, 1, 1);
        Record(handler, 2, 9);
        DispatchStatisticsReport report = statistics.Capture();

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            writer.WriteStartObject();
            report.WriteHandlers(writer);
            writer.WriteEndObject();
        }

        using JsonDocument json = JsonDocument.Parse(stream.ToArray());
        double average = json.RootElement.GetProperty("Handlers")[0].GetProperty("AverageTimeMs").GetDouble();
        Assert.Equal(0.00019, average, precision: 10);
    }

    private static void Record(HandlerStatistics handler, long ticks, int count)
    {
        for (int i = 0; i < count; i++)
        {
            handler.Record(ticks);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan by) => _timestamp += by.Ticks;
    }
}
