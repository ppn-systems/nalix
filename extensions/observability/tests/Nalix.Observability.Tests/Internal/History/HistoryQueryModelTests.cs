// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Checks every figure of a series against an independent model: the test keeps, in plain lists, what was known at
/// each tick of a long random run, and computes averages and maxima from those lists alone.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryQueryModelTests : IDisposable
{
    private const int Ticks = 2_500;
    private const int MetricCount = 12;

    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    private enum Shape
    {
        Fraction,
        Small,
        Large,
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Series_AfterARandomRun_MatchesTheModel(int seed)
    {
        Random random = new(seed);
        List<(long Time, double?[] Values)> model = [];
        List<long> runLengths = this.RECORD(random, model);
        using HistoryRecorder recorder = _directory.CreateRecorder();

        long first = model.Min(t => t.Time);
        long last = model.Max(t => t.Time);
        foreach (int points in new[] { 1, 7, 600, 2_000 })
        {
            ASSERT_SERIES(recorder, model, first, last, points);
        }

        for (int i = 0; i < 40; i++)
        {
            long from = first + random.NextInt64(last - first);
            long to = from + 1 + random.NextInt64(i % 2 == 0 ? last - from : 120_000);
            ASSERT_SERIES(recorder, model, from, to, random.Next(1, 300));
        }

        this.ASSERT_ELAPSED(runLengths, model.Count);
    }

    // Writes the random run and returns the length of every writer run by the monotonic clock.
    private List<long> RECORD(Random random, List<(long Time, double?[] Values)> model)
    {
        List<long> runLengths = [];
        double[] values = new double[MetricCount];
        bool[] known = new bool[MetricCount];
        for (int m = 0; m < MetricCount; m++)
        {
            values[m] = NEXT_VALUE(random, m);
        }

        // Starts early enough that the run crosses midnight.
        long wall = s_day + 86_400_000 - (Ticks / 2 * 10_000L);
        long clock = 1_000;
        long runStart = 0;
        long runEnd = 0;
        bool runHasSample = false;
        HistoryWriter writer = new(_directory.FullPath);
        try
        {
            for (int tick = 0; tick < Ticks; tick++)
            {
                long advance = random.Next(10) == 0 ? random.Next(1, 3) : random.Next(5_000, 15_000);
                clock += advance;
                wall += advance;

                // The wall clock is corrected now and then, without going back over midnight.
                if (random.Next(100) == 0)
                {
                    long corrected = wall + random.Next(-20_000, 40_000);
                    wall = HistoryFormat.DayOf(corrected) == HistoryFormat.DayOf(wall) ? corrected : wall;
                }

                if (random.Next(250) == 0)
                {
                    writer.Dispose();
                    writer = new HistoryWriter(_directory.FullPath);
                    if (runHasSample)
                    {
                        runLengths.Add(runEnd - runStart);
                        runHasSample = false;
                    }

                    // A new process has a monotonic clock of its own.
                    clock = random.Next(1, 100_000);
                }

                for (int m = 0; m < MetricCount; m++)
                {
                    switch (random.Next(20))
                    {
                        case 0:
                            known[m] = false;
                            break;
                        case 1:
                            known[m] = true; // back, with the value it had
                            break;
                        case 2:
                        case 3:
                        case 4:
                            values[m] = NEXT_VALUE(random, m);
                            known[m] = true;
                            break;
                        default:
                            break; // stays
                    }
                }

                // Sometimes nothing at all changes for a long while, or everything is gone.
                if (tick % 700 is > 600 and < 650)
                {
                    Array.Fill(known, false);
                }

                writer.Begin(wall, clock);
                for (int m = 0; m < MetricCount; m++)
                {
                    if (known[m])
                    {
                        writer.Write(HistoryTestSupport.MetricName(m), values[m]);
                    }
                }

                // A sample that fails half way never reaches the file.
                if (random.Next(200) == 0)
                {
                    continue;
                }

                writer.End();
                model.Add((wall, [.. Enumerable.Range(0, MetricCount).Select(m => known[m] ? values[m] : (double?)null)]));
                runStart = runHasSample ? runStart : clock;
                runEnd = clock;
                runHasSample = true;
            }
        }
        finally
        {
            writer.Dispose();
        }

        if (runHasSample)
        {
            runLengths.Add(runEnd - runStart);
        }

        return runLengths;
    }

    private static Shape SHAPE(int metric) => (Shape)(metric % 3);

    private static double NEXT_VALUE(Random random, int metric)
    {
        // The last metric of each shape also jumps between small and large, so it moves between both encodings.
        Shape shape = metric >= MetricCount - 3 && random.Next(2) == 0 ? Shape.Large : SHAPE(metric);
        return shape switch
        {
            Shape.Fraction => 0.001 + (random.NextDouble() * 1_000),
            Shape.Small => random.Next(0, 5),
            Shape.Large => (metric % 2 == 0 ? 1 : -1) * random.Next(4) switch
            {
                0 => 16_777_216d + random.Next(0, 4),
                1 => 1L << random.Next(24, 40),
                2 => 100_000_000_000d + random.Next(0, 10),
                _ => random.NextInt64(1_000_000_000, 90_000_000_000_000),
            },
            _ => throw new InvalidOperationException(),
        };
    }

    private static void ASSERT_SERIES(HistoryRecorder recorder, List<(long Time, double?[] Values)> model, long from, long to, int points)
    {
        List<string> metrics = [.. Enumerable.Range(0, MetricCount).Select(HistoryTestSupport.MetricName)];
        using BufferLease lease = HistoryQuery.Series(recorder, from, to, points, metrics);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        long step = json.RootElement.GetProperty("step").GetInt64();
        int buckets = json.RootElement.GetProperty("t").GetArrayLength();

        List<double>[,] expected = new List<double>[MetricCount, buckets];
        foreach ((long time, double?[] values) in model)
        {
            if (time < from || time > to)
            {
                continue;
            }

            int bucket = (int)Math.Min(buckets - 1, (time - from) / step);
            for (int m = 0; m < MetricCount; m++)
            {
                if (values[m] is double value)
                {
                    (expected[m, bucket] ??= []).Add(value);
                }
            }
        }

        for (int m = 0; m < MetricCount; m++)
        {
            JsonElement series = json.RootElement.GetProperty("series").GetProperty(metrics[m]);
            double?[] average = HistoryTestSupport.Buckets(series.GetProperty("avg"));
            double?[] maximum = HistoryTestSupport.Buckets(series.GetProperty("max"));
            for (int b = 0; b < buckets; b++)
            {
                string where = $"metric {m}, bucket {b} of [{from}, {to}] in {points}";
                if (expected[m, b] is not { } known)
                {
                    Assert.True(average[b] is null && maximum[b] is null, where + ": nothing was known");
                    continue;
                }

                Assert.True(average[b] is not null && maximum[b] is not null, where + ": values were known");
                ASSERT_CLOSE(known.Average(), average[b]!.Value, where + " avg");

                double max = known.Max();
                if (max == Math.Truncate(max))
                {
                    Assert.True(max == maximum[b]!.Value, $"{where} max: expected {max}, got {maximum[b]}");
                }
                else
                {
                    ASSERT_CLOSE(max, maximum[b]!.Value, where + " max");
                }
            }
        }
    }

    // Large figures: within one unit or 1e-9 of their size. Others: within 32-bit float precision.
    private static void ASSERT_CLOSE(double expected, double actual, string where)
    {
        double size = Math.Abs(expected);
        double tolerance = size >= 16_777_216 ? Math.Max(1, size * 1e-9) : size * 2e-7;
        Assert.True(Math.Abs(expected - actual) <= tolerance, $"{where}: expected {expected:R}, got {actual:R}");
    }

    private void ASSERT_ELAPSED(List<long> runLengths, int samples)
    {
        List<long> recorded = [];
        int count = 0;
        foreach (string path in Directory.GetFiles(_directory.FullPath).Order(StringComparer.Ordinal))
        {
            using HistoryReader reader = new(path);
            while (reader.Next())
            {
                if (!reader.IsSample())
                {
                    continue;
                }

                count++;
                if (reader.Sample.Elapsed == 0)
                {
                    recorded.Add(0);
                }
                else
                {
                    recorded[^1] += reader.Sample.Elapsed;
                }
            }
        }

        Assert.Equal(samples, count);
        Assert.Equal(2, Directory.GetFiles(_directory.FullPath).Length);
        Assert.Equal(runLengths, recorded);
    }
}
