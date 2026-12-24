// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Figures the history once answered wrongly: quiet ticks, large whole numbers and answers with the longest numbers.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryQueryRegressionTests : IDisposable
{
    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Series_WhenTicksChangeNothing_CountsThemInAveragesBucketsAndCatalog()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            double[] values = [10, 10, 10, 10, 10, 20];
            for (int i = 0; i < values.Length; i++)
            {
                HistoryTestSupport.WriteSample(writer, s_day + (i * 10_000), ("A.Value", values[i]));
            }
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        double?[] one = HistoryTestSupport.Query(recorder, s_day, s_day + 59_999, 1, "A.Value").Average;
        double?[] six = HistoryTestSupport.Query(recorder, s_day, s_day + 59_999, 6, "A.Value").Average;
        using BufferLease lease = HistoryQuery.Catalog(recorder, s_day, s_day + 59_999);
        using JsonDocument catalog = JsonDocument.Parse(lease.Memory);

        Assert.Equal(11.67, Assert.Single(one)!.Value, 2);
        Assert.Equal([10d, 10d, 10d, 10d, 10d, 20d], six);
        Assert.Equal(6, catalog.RootElement.GetProperty("days")[0].GetProperty("samples").GetInt32());
    }

    [Fact]
    public void Series_WhenValuesAreLargeWholeNumbers_ReturnsThemExactly()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day, ("A.Value", 100_000_000_001));
            HistoryTestSupport.WriteSample(writer, s_day + 10_000, ("A.Value", 100_000_000_003));
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        (double?[] average, double?[] maximum) = HistoryTestSupport.Query(recorder, s_day, s_day + 19_999, 2, "A.Value");

        Assert.Equal([100_000_000_001d, 100_000_000_003d], average);
        Assert.Equal([100_000_000_001d, 100_000_000_003d], maximum);
        Assert.Equal(100_000_000_002d, HistoryTestSupport.Query(recorder, s_day, s_day + 19_999, 1, "A.Value").Average[0]);
    }

    [Theory]
    [InlineData(999_999_999_999_999d)]
    [InlineData(-99_999_999_999_999d)]
    public void Series_WhenEveryBucketHoldsLongestWholeNumbers_StaysWithinBudget(double longest)
    {
        const int Budget = 96 * 1024;
        const int MetricCount = HistoryQuery.MaxMetrics;
        long to = s_day + 86_399_999;
        int points = HistoryQuery.FitPoints(HistoryQuery.MaxPoints, MetricCount, Budget);
        long step = Math.Max(1, (to - s_day + points - 1) / points);
        List<string> metrics = [.. Enumerable.Range(0, MetricCount).Select(HistoryTestSupport.MetricName)];
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            for (int b = 0; b < points; b++)
            {
                HistoryTestSupport.WriteSample(writer, s_day + (b * step), [.. metrics.Select(m => (m, longest))]);
            }
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Series(recorder, s_day, to, points, metrics);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        JsonElement last = json.RootElement.GetProperty("series").GetProperty(metrics[^1]);

        Assert.True(lease.Length <= Budget, $"{points} points for {MetricCount} metrics produced {lease.Length} bytes");
        Assert.All(HistoryTestSupport.Buckets(last.GetProperty("avg")), v => Assert.Equal(longest, v));
        Assert.All(HistoryTestSupport.Buckets(last.GetProperty("max")), v => Assert.Equal(longest, v));
    }
}
