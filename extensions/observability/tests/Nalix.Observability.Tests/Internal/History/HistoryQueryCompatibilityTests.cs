// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Text;
using Nalix.Environment.Memory;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies that day files written by older versions keep their answers and can be continued.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class HistoryQueryCompatibilityTests : IDisposable
{
    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void Series_WhenFileIsInTheOldFormat_AnswersAsOlderVersionsDid()
    {
        OldFile().Save(_directory.DayFile(s_day));

        using HistoryRecorder recorder = _directory.CreateRecorder();
        using BufferLease lease = HistoryQuery.Series(recorder, s_day, s_day + 39_999, 4, ["A.Value", "B.Value"]);
        string json = Encoding.UTF8.GetString(lease.Span);

        // Captured from the reader as it was before the new record existed.
        const string Expected = """
            {"from":1793059200000,"to":1793059239999,"step":10000,"t":[1793059200000,1793059210000,1793059220000,1793059230000],"series":{"A.Value":{"avg":[15,20,null,20],"max":[20,20,null,20]},"B.Value":{"avg":[7,7,null,9],"max":[7,7,null,9]}}}
            """;
        Assert.Equal(Expected, json);
    }

    [Fact]
    public void Series_WhenOldFileHoldsALargeValue_AnswersTheStoredFloat()
    {
        new OldHistoryFile().Column(0, "A.Value").Sample(s_day, (0, 100_000_000_000f)).Save(_directory.DayFile(s_day));

        using HistoryRecorder recorder = _directory.CreateRecorder();
        (double?[] average, double?[] maximum) = HistoryTestSupport.Query(recorder, s_day, s_day + 999, 1, "A.Value");

        Assert.Equal((double)100_000_000_000f, average[0]);
        Assert.Equal((double)100_000_000_000f, maximum[0]);
    }

    [Fact]
    public void Series_WhenOldDayFileIsContinued_GivesTheValuesOfBothParts()
    {
        OldFile().Save(_directory.DayFile(s_day));
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, s_day + 40_000, ("A.Value", 50), ("C.Value", 3));
            HistoryTestSupport.WriteSample(writer, s_day + 50_000, ("A.Value", 50), ("C.Value", 3));
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();
        long to = s_day + 59_999;

        Assert.Equal([15d, 20d, null, 20d, 50d, 50d], HistoryTestSupport.Query(recorder, s_day, to, 6, "A.Value").Average);

        // B stopped with the old part: the first new sample lists everything known, and B is not among it.
        Assert.Equal([7d, 7d, null, 9d, null, null], HistoryTestSupport.Query(recorder, s_day, to, 6, "B.Value").Average);
        Assert.Equal([null, null, null, null, 3d, 3d], HistoryTestSupport.Query(recorder, s_day, to, 6, "C.Value").Average);
    }

    // Samples at 0, 1, 10 and 30 s; nothing changed in the third bucket, so the old writer left it empty.
    private static OldHistoryFile OldFile() => new OldHistoryFile()
        .Column(0, "A.Value")
        .Column(1, "B.Value")
        .Sample(s_day, (0, 10f), (1, 7f))
        .Sample(s_day + 1_000, (0, 20f))
        .Sample(s_day + 10_000, (0, 20f))
        .Sample(s_day + 30_000, (0, 20f), (1, 9f));

    /// <summary>
    /// Builds a day file byte by byte in the format older versions wrote (column and 0x02 sample records only),
    /// without going through the code under test.
    /// </summary>
    private sealed class OldHistoryFile
    {
        private readonly List<byte> _bytes = [.. "NXH1"u8];

        public OldHistoryFile Column(ushort id, string name)
        {
            Span<byte> head = stackalloc byte[4];
            head[0] = 0x01;
            BinaryPrimitives.WriteUInt16LittleEndian(head[1..], id);
            head[3] = (byte)Encoding.UTF8.GetByteCount(name);
            _bytes.AddRange(head);
            _bytes.AddRange(Encoding.UTF8.GetBytes(name));
            return this;
        }

        public OldHistoryFile Sample(long time, params (ushort Id, float Value)[] pairs)
        {
            Span<byte> head = stackalloc byte[11];
            head[0] = 0x02;
            BinaryPrimitives.WriteInt64LittleEndian(head[1..], time);
            BinaryPrimitives.WriteUInt16LittleEndian(head[9..], (ushort)pairs.Length);
            _bytes.AddRange(head);

            Span<byte> pair = stackalloc byte[6];
            foreach ((ushort id, float value) in pairs)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(pair, id);
                BinaryPrimitives.WriteSingleLittleEndian(pair[2..], value);
                _bytes.AddRange(pair);
            }

            return this;
        }

        public void Save(string path)
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [.. _bytes]);
        }
    }
}
