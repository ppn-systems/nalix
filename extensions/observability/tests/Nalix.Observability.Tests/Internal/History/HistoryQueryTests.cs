// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Contracts;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies the bucketed series, the catalog and the query parsing done by <see cref="HistoryQuery"/>.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryQueryTests : IDisposable
{
    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Series_WhenSamplesSpanBuckets_ReturnsAverageAndMaxWithCarriedValues()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            // A.Value: 10, 20 in bucket 0; 20 then 40 in bucket 1. B.Value never changes, so only the first
            // sample stores it and the query carries it forward.
            HistoryTestSupport.WriteSample(writer, s_day + 0, ("A.Value", 10), ("B.Value", 7));
            HistoryTestSupport.WriteSample(writer, s_day + 1_000, ("A.Value", 20), ("B.Value", 7));
            HistoryTestSupport.WriteSample(writer, s_day + 10_000, ("A.Value", 20), ("B.Value", 7), ("C.Other", 1));
            HistoryTestSupport.WriteSample(writer, s_day + 11_000, ("A.Value", 40), ("B.Value", 7));
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Series(recorder, s_day, s_day + 19_999, 2, ["A.Value", "B.Value", "Missing"]);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        JsonElement series = json.RootElement.GetProperty("series");

        Assert.Equal(10_000, json.RootElement.GetProperty("step").GetInt64());
        Assert.Equal([15d, 30d], HistoryTestSupport.Values(series.GetProperty("A.Value").GetProperty("avg")));
        Assert.Equal([20d, 40d], HistoryTestSupport.Values(series.GetProperty("A.Value").GetProperty("max")));
        Assert.Equal([7d, 7d], HistoryTestSupport.Values(series.GetProperty("B.Value").GetProperty("avg")));
        Assert.All(series.GetProperty("Missing").GetProperty("avg").EnumerateArray(), v => Assert.Equal(JsonValueKind.Null, v.ValueKind));
    }

    [Fact]
    public void Catalog_WhenDaysRecorded_ListsDaysAndMetrics()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day + 5_000, ("Process.WorkingSetBytes", 1));
            HistoryTestSupport.WriteSample(writer, s_day + 86_400_000 + 5_000, ("Connections.TotalConnections", 2));
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Catalog(recorder, s_day, s_day + (2 * 86_400_000));
        using JsonDocument json = JsonDocument.Parse(lease.Memory);

        string[] days = [.. json.RootElement.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("date").GetString()!)];
        string[] metrics = [.. json.RootElement.GetProperty("metrics").EnumerateArray().Select(m => m.GetString()!)];
        Assert.Equal(["2026-10-27", "2026-10-28"], days);
        Assert.Equal(["Connections.TotalConnections", "Process.WorkingSetBytes"], metrics);
        Assert.Equal(10_000, json.RootElement.GetProperty("interval").GetInt64());
    }

    [Fact]
    public void TryParse_WhenQueryIsMalformedOrInverted_ReturnsFalse()
    {
        Assert.False(HistoryQuery.TryParse("not json"u8, out _, out _, out _, out _));
        Assert.False(HistoryQuery.TryParse("""{"from":10,"to":5}"""u8, out _, out _, out _, out _));
    }

    [Theory]
    [InlineData("""{"from":-9223372036854775808,"to":9223372036854775807}""")]
    [InlineData("""{"from":0,"to":9223372036854775807}""")]
    [InlineData("""{"from":-1,"to":5}""")]
    [InlineData("""{"from":0,"to":253402300800000}""")]
    [InlineData("""{"from":-9000000000000000000,"to":9000000000000000000}""")]
    public void TryParse_WhenRangeIsOutsideSupportedWindow_ReturnsFalse(string json)
    {
        Assert.False(HistoryQuery.TryParse(System.Text.Encoding.UTF8.GetBytes(json), out _, out _, out _, out _));
    }

    [Fact]
    public void TryParse_WhenRangeIsAtSupportedWindowEdges_AcceptsIt()
    {
        string json = $$"""{"from":0,"to":{{HistoryQuery.MaxUnixMilliseconds}}}""";

        Assert.True(HistoryQuery.TryParse(System.Text.Encoding.UTF8.GetBytes(json), out long from, out long to, out _, out _));
        Assert.Equal((0, HistoryQuery.MaxUnixMilliseconds), (from, to));
    }

    [Fact]
    public void Series_WhenSpanIsWholeSupportedWindow_ReturnsBoundedBuckets()
    {
        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Series(recorder, 0, HistoryQuery.MaxUnixMilliseconds, HistoryQuery.MaxPoints, ["Missing"]);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);

        Assert.Equal(HistoryQuery.MaxPoints, json.RootElement.GetProperty(RuntimeObservationHistory.Times).GetArrayLength());
    }

    [Fact]
    public void TryParse_WhenQueryIsValid_ClampsPointsAndIgnoresUnknownFields()
    {
        Assert.True(HistoryQuery.TryParse("""{"from":1,"to":5,"points":99999,"metrics":["a","b"],"extra":{"x":1}}"""u8, out long from, out long to, out int points, out List<string> metrics));
        Assert.Equal((1, 5, HistoryQuery.MaxPoints), (from, to, points));
        Assert.Equal(["a", "b"], metrics);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(32)]
    public void FitPoints_WhenManyMetricsRequested_KeepsWorstCaseResponseWithinBudget(int metricCount)
    {
        const int Budget = 96 * 1024;

        int points = HistoryQuery.FitPoints(HistoryQuery.MaxPoints, metricCount, Budget);

        // Worst case per bucket: a 15-byte time plus avg and max of 16 bytes each (15-character float and comma) per metric.
        long worstCase = 1024 + (metricCount * 96) + (points * (15 + (metricCount * 2 * 16)));
        Assert.InRange(points, 2, HistoryQuery.MaxPoints);
        Assert.True(worstCase <= Budget, $"{points} points for {metricCount} metrics can reach {worstCase} bytes");
    }

    [Fact]
    public void Series_WhenEveryBucketHoldsLongestFloats_StaysWithinBudget()
    {
        const int Budget = 96 * 1024;
        const int MetricCount = HistoryQuery.MaxMetrics;
        long to = HistoryTestSupport.Day + 86_399_999;
        int points = HistoryQuery.FitPoints(HistoryQuery.MaxPoints, MetricCount, Budget);
        long step = Math.Max(1, (to - HistoryTestSupport.Day + points - 1) / points);
        List<string> metrics = [.. Enumerable.Range(0, MetricCount).Select(HistoryTestSupport.MetricName)];

        // Both values are written as 15-character JSON floats (-1.02125844E-22 and -1.02125863E-22). They alternate so
        // the writer, which skips unchanged values, stores one sample per bucket for every metric.
        double[] longest = [-1.021258444374908E-22, -1.0212586337015253E-22];
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            for (int b = 0; b < points; b++)
            {
                double value = longest[b % 2];
                HistoryTestSupport.WriteSample(writer, HistoryTestSupport.Day + (b * step), [.. metrics.Select(m => (m, value))]);
            }
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Series(recorder, HistoryTestSupport.Day, to, points, metrics);

        Assert.True(lease.Length <= Budget, $"{points} points for {MetricCount} metrics produced {lease.Length} bytes");
    }

    [Fact]
    public void Catalog_WhenMetricNamesExceedBudget_TruncatesAndFlagsIt()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            writer.Begin(HistoryTestSupport.Day, HistoryTestSupport.Day);
            for (int i = 0; i < 2_000; i++)
            {
                writer.Write("Section.AVeryLongMetricNameThatTakesSpace" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), i);
            }

            writer.End();
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Catalog(recorder, HistoryTestSupport.Day, HistoryTestSupport.Day + 1_000, 16 * 1024);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);

        Assert.True(lease.Length <= 16 * 1024, $"catalog is {lease.Length} bytes");
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        Assert.InRange(json.RootElement.GetProperty(RuntimeObservationHistory.Metrics).GetArrayLength(), 1, 1_999);
    }

    [Fact]
    public void Catalog_WhenManyDaysAreRecorded_KeepsTheMostRecentDaysWithinBudget()
    {
        const int Budget = 8 * 1024;
        const int Days = 200;
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            for (int d = 0; d < Days; d++)
            {
                HistoryTestSupport.WriteSample(writer, s_day + (d * 86_400_000L), ("A.Value", d));
            }
        }

        using HistoryRecorder recorder = _directory.CreateRecorder(retentionDays: 10_000);
        using BufferLease lease = HistoryQuery.Catalog(recorder, 0, HistoryQuery.MaxUnixMilliseconds, Budget);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        JsonElement days = json.RootElement.GetProperty(RuntimeObservationHistory.Days);

        Assert.True(lease.Length <= Budget, $"catalog is {lease.Length} bytes");
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        Assert.InRange(days.GetArrayLength(), 1, Days - 1);

        // The newest day is kept, and the days stay in date order.
        string newest = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(s_day + ((Days - 1) * 86_400_000L)).UtcDateTime)
            .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(newest, days[days.GetArrayLength() - 1].GetProperty("date").GetString());
    }

    [Fact]
    public void Series_WhenAMetricIsRequestedTwice_ReturnsItOnceWithItsValues()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day + 1_000, ("A.Value", 5));
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Series(recorder, s_day, s_day + 19_999, 2, ["A.Value", "A.Value"]);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        List<JsonProperty> entries = [.. json.RootElement.GetProperty("series").EnumerateObject()];

        JsonProperty entry = Assert.Single(entries);
        Assert.Equal("A.Value", entry.Name);
        JsonElement avg = entry.Value.GetProperty("avg");
        Assert.Equal(2, avg.GetArrayLength());
        Assert.Equal(5d, avg[0].GetDouble());
    }

    [Fact]
    public void Catalog_WhenMetricNamesNeedJsonEscaping_StaysWithinBudget()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            writer.Begin(HistoryTestSupport.Day, HistoryTestSupport.Day);
            for (int i = 0; i < 2_000; i++)
            {
                // '+' (nested type names) is written as \u002B: six bytes for one character.
                writer.Write("Instances.Outer+Inner+Type+Name+" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), i);
            }

            writer.End();
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Catalog(recorder, HistoryTestSupport.Day, HistoryTestSupport.Day + 1_000, 16 * 1024);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);

        Assert.True(lease.Length <= 16 * 1024, $"catalog is {lease.Length} bytes");
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
    }
}
