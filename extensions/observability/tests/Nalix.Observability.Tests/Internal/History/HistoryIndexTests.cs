// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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

    [Fact]
    public void Series_WhenOneHourOfAFullDayIsAsked_DecodesOnlyItsBlocks()
    {
        this.WRITE(s_day, 8_640, "A.Value");

        using (HistoryQuery.Series(_warm, s_day + 36_000_000, s_day + 39_599_999, 360, ["A.Value"]))
        {
        }

        Assert.InRange(_warm.Index.SamplesDecoded, 360, 360 + (2 * HistoryFormat.FullInterval));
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
