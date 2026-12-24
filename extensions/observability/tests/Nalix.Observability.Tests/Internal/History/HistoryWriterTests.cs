// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies what <see cref="HistoryWriter"/> persists: one sample per tick holding what changed and stable column ids across reopen.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryWriterTests : IDisposable
{
    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Write_WhenValueUnchanged_WritesItOnlyOnce()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            for (int i = 0; i < 3; i++)
            {
                writer.Begin(s_day + (i * 10_000));
                writer.Write("A.Constant", 5);
                writer.Write("A.Counter", i);
                writer.End();
            }
        }

        List<(long Time, int Pairs)> samples = [];
        using HistoryReader reader = new(_directory.DayFile(s_day));
        Assert.True(reader.IsValid);
        while (reader.Next())
        {
            if (reader.IsSample)
            {
                samples.Add((reader.Sample.Time, reader.Sample.Count));
            }
        }

        Assert.Equal([(s_day, 2), (s_day + 10_000, 1), (s_day + 20_000, 1)], samples);
    }

    [Fact]
    public void Begin_AfterSampleFailedBeforeEnd_WritesColumnAndValueAgain()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            // A sample that fails after Write but before End (for example while flattening the snapshot).
            writer.Begin(s_day);
            writer.Write("A.Value", 1);

            writer.Begin(s_day + 1000);
            writer.Write("A.Value", 1);
            writer.End();
        }

        List<string> columns = [];
        List<(long Time, ushort Id, double Value)> pairs = [];
        using HistoryReader reader = new(_directory.DayFile(s_day));
        while (reader.Next())
        {
            if (reader.Kind == HistoryFormat.ColumnTag)
            {
                columns.Add(reader.Column.Id + ":" + reader.Column.Name);
            }
            else if (reader.IsSample)
            {
                for (int i = 0; i < reader.Sample.Count; i++)
                {
                    (ushort id, MetricValue value) = reader.Sample[i];
                    pairs.Add((reader.Sample.Time, id, value.Number));
                }
            }
        }

        Assert.Equal(["0:A.Value"], columns);
        Assert.Equal([(s_day + 1000, (ushort)0, 1d)], pairs);
    }

    [Fact]
    public void Write_WhenDayFileExists_ContinuesWithSameColumnIds()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            writer.Begin(s_day);
            writer.Write("A.First", 1);
            writer.End();
        }

        using (HistoryWriter writer = new(_directory.FullPath))
        {
            writer.Begin(s_day + 1000);
            writer.Write("A.First", 1);
            writer.Write("A.Second", 2);
            writer.End();
        }

        List<string> columns = [];
        using HistoryReader reader = new(_directory.DayFile(s_day));
        while (reader.Next())
        {
            if (reader.Kind == HistoryFormat.ColumnTag)
            {
                columns.Add(reader.Column.Id + ":" + reader.Column.Name);
            }
        }

        Assert.Equal(["0:A.First", "1:A.Second"], columns);
    }

    [Fact]
    public void Write_WhenDayFileHasTornTail_KeepsNewSamplesReadable()
    {
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day, ("A", 1));
        }

        // A crash mid-write leaves the record tag and part of the timestamp of the next sample.
        using (FileStream file = new(_directory.DayFile(s_day), FileMode.Append))
        {
            file.Write([HistoryFormat.OldSampleTag, 0x10, 0x27, 0x00]);
        }

        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day + 1000, ("A", 2));
        }

        List<(long Time, double Value)> samples = [];
        using HistoryReader reader = new(_directory.DayFile(s_day));
        while (reader.Next())
        {
            if (reader.IsSample)
            {
                samples.Add((reader.Sample.Time, reader.Sample[0].Value.Number));
            }
        }

        Assert.Equal([(s_day, 1d), (s_day + 1000, 2d)], samples);
    }

    [Fact]
    public void Write_WhenDayFileHasNoHistoryHeader_StartsTheFileOverSoNewSamplesAreReadable()
    {
        _ = Directory.CreateDirectory(_directory.FullPath);

        // A file left zero-filled by a crash before its first flush reached the disk has no magic.
        File.WriteAllBytes(_directory.DayFile(s_day), new byte[16]);

        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day + 1000, ("A", 2));
        }

        List<(long Time, double Value)> samples = [];
        using HistoryReader reader = new(_directory.DayFile(s_day));
        Assert.True(reader.IsValid);
        while (reader.Next())
        {
            if (reader.IsSample)
            {
                samples.Add((reader.Sample.Time, reader.Sample[0].Value.Number));
            }
        }

        Assert.Equal([(s_day + 1000, 2d)], samples);
    }
}
