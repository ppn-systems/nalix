// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies that an index built earlier never changes an answer, and how much a question reads.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryIndexTests : IDisposable
{
    private const long NextDay = 86_400_000;

    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();
    private readonly HistoryRecorder _warm;

    public HistoryIndexTests() => _warm = _directory.CreateRecorder();

    public void Dispose()
    {
        _warm.Dispose();
        _directory.Dispose();
    }

    [Fact]
    public void Open_WhenAnOldFileIsContinued_AnswersAsANewRecorder()
    {
        OldFile().Save(_directory.DayFile(s_day));
        this.ASSERT_AS_NEW();

        this.WRITE(s_day + 40_000, 200, "A.Value", "C.Value");

        this.ASSERT_AS_NEW();
    }

    [Fact]
    public void Open_WhenTheFileHasATornEndThatIsLaterCut_AnswersAsANewRecorder()
    {
        this.WRITE(s_day, 100, "A.Value");
        using (FileStream file = new(_directory.DayFile(s_day), FileMode.Append))
        {
            file.Write([HistoryFormat.SampleTag, 0, 1, 2, 3]);
        }

        this.ASSERT_AS_NEW();
        this.ASSERT_AS_NEW();
        this.WRITE(s_day + 1_000_000, 100, "A.Value", "B.Value");

        this.ASSERT_AS_NEW();
    }

    [Fact]
    public void Open_WhenAFileThatWasNoHistoryFileBecomesOne_AnswersAsANewRecorder()
    {
        _ = Directory.CreateDirectory(_directory.FullPath);
        File.WriteAllBytes(_directory.DayFile(s_day), new byte[512]);
        this.ASSERT_AS_NEW();
        this.ASSERT_AS_NEW();

        this.WRITE(s_day, 100, "A.Value");

        this.ASSERT_AS_NEW();
    }

    [Fact]
    public void Open_WhenAFileWasDeleted_AnswersAsANewRecorder()
    {
        this.WRITE(s_day, 100, "A.Value");
        this.WRITE(s_day + NextDay, 100, "B.Value");
        this.ASSERT_AS_NEW();

        File.Delete(_directory.DayFile(s_day));

        this.ASSERT_AS_NEW();
    }

    [Theory]
    [InlineData(50)]
    [InlineData(100)]
    [InlineData(300)]
    public void Open_WhenAFileWasReplacedByAnother_AnswersAsANewRecorder(int samples)
    {
        this.WRITE(s_day, 100, "A.Value");
        this.ASSERT_AS_NEW();

        File.Delete(_directory.DayFile(s_day));
        this.WRITE(s_day + 5_000, samples, "B.Value");

        this.ASSERT_AS_NEW();
    }

    // Same length and the same last samples: only the write time tells that the file is another one.
    [Fact]
    public void Open_WhenTheReplacementDiffersOnlyFarFromItsEnd_AnswersAsANewRecorder()
    {
        this.WRITE(s_day, 1_000, "A.Value");
        this.ASSERT_AS_NEW();
        string path = _directory.DayFile(s_day);
        byte[] bytes = File.ReadAllBytes(path);
        DateTime written = File.GetLastWriteTimeUtc(path);

        bytes[bytes.AsSpan().IndexOf("A.Value"u8)] = (byte)'B';
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, written.AddSeconds(1));

        this.ASSERT_AS_NEW();
    }

    [Fact]
    public void Open_WhenAListedFileIsGone_TreatsItAsNotThere()
    {
        this.WRITE(s_day, 100, "A.Value");
        string expected = this.ANSWERS(_warm);

        // Listed like a file, but gone by the time it is opened.
        _ = File.CreateSymbolicLink(_directory.DayFile(s_day + NextDay), Path.Combine(_directory.FullPath, "gone"));

        Assert.Equal(expected, this.ANSWERS(_warm));
    }

    [Fact]
    public void Open_WhenDaysHoldTheSameNames_HoldsEachNameOnce()
    {
        this.WRITE(s_day, 1, "A.Value");
        this.WRITE(s_day + NextDay, 1, "A.Value");

        using HistoryReader? first = _warm.Index.Open(_directory.DayFile(s_day), out HistoryFileIndex one);
        using HistoryReader? second = _warm.Index.Open(_directory.DayFile(s_day + NextDay), out HistoryFileIndex other);

        Assert.Same(one.Columns[0].Name, other.Columns[0].Name);
    }

    // Every block the hour does not need gets sample times inside the hour after the index was built: a query that
    // decoded one of them would count its samples.
    [Fact]
    public void Series_WhenOneHourOfAFullDayIsAsked_DecodesOnlyItsBlocks()
    {
        this.WRITE(s_day, 8_640, "A.Value");
        long from = s_day + 36_000_000;
        long to = s_day + 39_599_999;
        string expected = this.HOUR(from, to);

        string path = _directory.DayFile(s_day);
        long firstNeeded = 3_600 / HistoryFormat.FullInterval * HistoryFormat.FullInterval;
        long pastNeeded = ((3_959 / HistoryFormat.FullInterval) + 1) * HistoryFormat.FullInterval;
        byte[] bytes = File.ReadAllBytes(path);
        DateTime written = File.GetLastWriteTimeUtc(path);
        int sample = 0;
        using (HistoryReader reader = new(path))
        {
            while (reader.Next())
            {
                if (!reader.IsSample())
                {
                    continue;
                }

                // The last 4 KiB stay: the index reads them to know the file is still the one it was built from.
                if ((sample < firstNeeded || sample >= pastNeeded) && reader.Position <= bytes.Length - 4096)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan((int)reader.Offset + 2), from);
                }

                sample++;
            }
        }

        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, written);

        Assert.Equal(expected, this.HOUR(from, to));
    }

    // Seen through the names: a name no other file holds is dropped with its file, so it is a new one afterwards.
    [Fact]
    public void Catalog_AfterAFileWasDeleted_DropsItsIndex()
    {
        this.WRITE(s_day, 1, "A.Value");
        string before = this.NAME(s_day);
        File.Delete(_directory.DayFile(s_day));

        using (HistoryQuery.Catalog(_warm, 0, HistoryQuery.MaxUnixMilliseconds))
        {
        }

        this.WRITE(s_day, 1, "A.Value");
        Assert.NotSame(before, this.NAME(s_day));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Query_WhenCancelled_EndsBeforeTheNextFile(bool catalog)
    {
        this.WRITE(s_day, 1, "A.Value");
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        _ = Assert.Throws<OperationCanceledException>(() =>
        {
            using BufferLease lease = catalog
                ? HistoryQuery.Catalog(_warm, s_day, s_day + NextDay, cancellationToken: cancellation.Token)
                : HistoryQuery.Series(_warm, s_day, s_day + NextDay, 2, ["A.Value"], cancellation.Token);
        });
    }

    // Older writers could give an id to a second name (see HistoryBlock.Columns).
    [Fact]
    public void Series_WhenAnOldFileDefinesAnIdTwice_GivesEachNameTheSamplesAfterItsDefinition()
    {
        new HistoryTestSupport.OldHistoryFile()
            .Column(0, "A.Value").Sample(s_day, (0, 1f))
            .Column(0, "B.Value").Sample(s_day + 10_000, (0, 2f))
            .Save(_directory.DayFile(s_day));

        using BufferLease lease = HistoryQuery.Series(_warm, s_day, s_day + 19_999, 2, ["A.Value", "B.Value"]);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        JsonElement series = json.RootElement.GetProperty("series");
        Assert.Equal([1d, 1d], HistoryTestSupport.Buckets(series.GetProperty("A.Value").GetProperty("avg")));
        Assert.Equal([null, 2d], HistoryTestSupport.Buckets(series.GetProperty("B.Value").GetProperty("avg")));
    }

    private string HOUR(long from, long to)
    {
        using BufferLease lease = HistoryQuery.Series(_warm, from, to, 360, ["A.Value"]);
        return Encoding.UTF8.GetString(lease.Span);
    }

    private string NAME(long day)
    {
        using HistoryReader? reader = _warm.Index.Open(_directory.DayFile(day), out HistoryFileIndex file);
        return file.Columns[0].Name;
    }

    private static HistoryTestSupport.OldHistoryFile OldFile() => new HistoryTestSupport.OldHistoryFile()
        .Column(0, "A.Value")
        .Column(1, "B.Value")
        .Sample(s_day, (0, 10f), (1, 7f))
        .Sample(s_day + 1_000, (0, 20f));

    // A sample every 10 s; the value of the first name changes with each, the others stay.
    private void WRITE(long start, int samples, params string[] names)
    {
        using HistoryWriter writer = new(_directory.FullPath);
        for (int i = 0; i < samples; i++)
        {
            HistoryTestSupport.WriteSample(writer, start + (i * 10_000L), [.. names.Select((name, n) => (name, n == 0 ? (double)i : n))]);
        }
    }

    private string ANSWERS(HistoryRecorder recorder)
        => HistoryTestSupport.Answers(recorder, s_day, s_day + (2 * NextDay), "A.Value", "B.Value", "C.Value");

    private void ASSERT_AS_NEW()
    {
        using HistoryRecorder fresh = _directory.CreateRecorder();
        Assert.Equal(this.ANSWERS(fresh), this.ANSWERS(_warm));
    }
}
