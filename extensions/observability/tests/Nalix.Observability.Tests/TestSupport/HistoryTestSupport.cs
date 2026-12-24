// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Internal.History;

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>
/// Shared fixtures for the history tests: the reference day, metric naming, sample writing and JSON value extraction.
/// </summary>
internal static class HistoryTestSupport
{
    /// <summary>The UTC midnight, in Unix milliseconds, of the day every history test writes into.</summary>
    internal static readonly long Day = new DateTimeOffset(2026, 10, 27, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    /// <summary>Returns the name of the synthetic metric with the given index.</summary>
    internal static string MetricName(int metric) => "Section.Metric" + metric.ToString(CultureInfo.InvariantCulture);

    /// <summary>Writes one sample holding the given name/value pairs at <paramref name="time"/>.</summary>
    internal static void WriteSample(HistoryWriter writer, long time, params (string Name, double Value)[] values)
    {
        writer.Begin(time, time);
        foreach ((string name, double value) in values)
        {
            writer.Write(name, value);
        }

        writer.End();
    }

    /// <summary>Reads a JSON array of numbers into a double array.</summary>
    internal static double[] Values(JsonElement array) => [.. array.EnumerateArray().Select(v => v.GetDouble())];

    /// <summary>Whether the reader stands on a sample record, of either kind.</summary>
    internal static bool IsSample(this HistoryReader reader) => reader.Kind is HistoryFormat.OldSampleTag or HistoryFormat.SampleTag;

    /// <summary>The number of pairs in a sample record.</summary>
    internal static int PairCount(this SampleRecord sample) => sample.NarrowCount + sample.WideCount;

    /// <summary>A pair of a sample record by position, the narrow ones first.</summary>
    internal static (ushort Column, MetricValue Value) Pair(this SampleRecord sample, int index)
        => index < sample.NarrowCount
            ? (sample.NarrowColumn(index), sample.NarrowValue(index))
            : (sample.WideColumn(index - sample.NarrowCount), sample.WideValue(index - sample.NarrowCount));

    /// <summary>Reads a JSON array of numbers and nulls.</summary>
    internal static double?[] Buckets(JsonElement array)
        => [.. array.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble())];

    /// <summary>Runs a series query for one metric and returns its buckets.</summary>
    internal static (double?[] Average, double?[] Maximum) Query(HistoryRecorder recorder, long from, long to, int points, string metric)
    {
        using BufferLease lease = HistoryQuery.Series(recorder, from, to, points, [metric]);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        JsonElement series = json.RootElement.GetProperty("series").GetProperty(metric);
        return (Buckets(series.GetProperty("avg")), Buckets(series.GetProperty("max")));
    }

    /// <summary>The bytes of the catalog and of two series over the range, as text.</summary>
    internal static string Answers(HistoryRecorder recorder, long from, long to, params string[] metrics)
    {
        using BufferLease catalog = HistoryQuery.Catalog(recorder, from, to);
        using BufferLease fine = HistoryQuery.Series(recorder, from, to, 600, [.. metrics]);
        using BufferLease coarse = HistoryQuery.Series(recorder, from, to, 7, [.. metrics]);
        return string.Join('\n', Encoding.UTF8.GetString(catalog.Span), Encoding.UTF8.GetString(fine.Span), Encoding.UTF8.GetString(coarse.Span));
    }

    /// <summary>
    /// Builds a day file byte by byte in the format older versions wrote (column and 0x02 sample records only),
    /// without going through the code under test.
    /// </summary>
    internal sealed class OldHistoryFile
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
