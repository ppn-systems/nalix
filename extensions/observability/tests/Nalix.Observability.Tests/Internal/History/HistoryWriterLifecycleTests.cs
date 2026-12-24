// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies the records <see cref="HistoryWriter"/> puts in the file over a run, and what survives a torn write.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryWriterLifecycleTests : IDisposable
{
    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void End_WhenNothingChanged_WritesAnEmptySample()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day, ("A", 1));
            HistoryTestSupport.WriteSample(writer, s_day + 10_000, ("A", 1));
        }

        Assert.Equal([(true, 0u, 1), (false, 10_000u, 0)], this.RECORDS().Select(r => (r.Full, r.Elapsed, r.Pairs.Count)));
    }

    [Fact]
    public void End_AfterManySamples_WritesEverySixtyFourthOneInFull()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            for (int i = 0; i < 130; i++)
            {
                HistoryTestSupport.WriteSample(writer, s_day + (i * 1_000), ("A", 1), ("B", 2));
            }
        }

        List<(bool Full, uint Elapsed, List<(ushort Id, double Value)> Pairs)> records = this.RECORDS();

        Assert.Equal([0, 64, 128], Enumerable.Range(0, records.Count).Where(i => records[i].Full));
        Assert.All(records, r => Assert.Equal(r.Full ? 2 : 0, r.Pairs.Count));
    }

    [Fact]
    public void End_WhenAMetricIsNotWritten_WritesNaNOnce()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day, ("A", 1));
            HistoryTestSupport.WriteSample(writer, s_day + 1_000);
            HistoryTestSupport.WriteSample(writer, s_day + 2_000);
        }

        List<(bool Full, uint Elapsed, List<(ushort Id, double Value)> Pairs)> records = this.RECORDS();

        Assert.True(double.IsNaN(Assert.Single(records[1].Pairs).Value));
        Assert.Empty(records[2].Pairs);
    }

    [Fact]
    public void Begin_WhenTheClockHasNotMoved_RecordsOneElapsedMillisecond()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            writer.Begin(s_day, 500);
            writer.End();
            writer.Begin(s_day + 1, 500);
            writer.End();
            writer.Begin(s_day + 2, 510);
            writer.End();
        }

        // The borrowed millisecond is taken back, so the values still add up to the length of the run.
        Assert.Equal([0u, 1u, 9u], this.RECORDS().Select(r => r.Elapsed));
    }

    [Fact]
    public void Write_WhenLastRecordIsCutAtAnyByte_NeverYieldsAWrongValueAndContinues()
    {
        string path = _directory.DayFile(s_day);
        long complete;
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day, ("A", 1), ("B", 100_000_000_001), ("C", 5));
            complete = new FileInfo(path).Length;
            HistoryTestSupport.WriteSample(writer, s_day + 10_000, ("A", 2), ("B", 100_000_000_003), ("D", 8));
        }

        byte[] whole = File.ReadAllBytes(path);
        for (int length = (int)complete; length < whole.Length; length++)
        {
            File.WriteAllBytes(path, whole[..length]);
            this.ASSERT_VALUES([1, null], [100_000_000_001, null], [5, null], [null, null]);

            using (HistoryWriter writer = new(_directory.FullPath))
            {
                HistoryTestSupport.WriteSample(writer, s_day + 20_000, ("A", 3), ("B", 100_000_000_005), ("D", 9));
            }

            this.ASSERT_VALUES([1, 3], [100_000_000_001, 100_000_000_005], [5, null], [null, 9]);
        }
    }

    // Expected values of A, B, C and D in the buckets [0 s, 20 s) and [20 s, 40 s).
    private void ASSERT_VALUES(double?[] a, double?[] b, double?[] c, double?[] d)
    {
        using HistoryRecorder recorder = _directory.CreateRecorder();
        foreach ((string metric, double?[] expected) in new[] { ("A", a), ("B", b), ("C", c), ("D", d) })
        {
            Assert.Equal(expected, HistoryTestSupport.Query(recorder, s_day, s_day + 39_999, 2, metric).Average);
        }
    }

    private List<(bool Full, uint Elapsed, List<(ushort Id, double Value)> Pairs)> RECORDS()
    {
        List<(bool, uint, List<(ushort, double)>)> records = [];
        using HistoryReader reader = new(_directory.DayFile(s_day));
        while (reader.Next())
        {
            if (reader.IsSample())
            {
                SampleRecord sample = reader.Sample;
                List<(ushort, double)> pairs = [];
                for (int i = 0; i < sample.PairCount(); i++)
                {
                    pairs.Add((sample.Pair(i).Column, sample.Pair(i).Value.Number));
                }

                records.Add((sample.IsFull, sample.Elapsed, pairs));
            }
        }

        return records;
    }
}
