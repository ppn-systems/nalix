// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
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
}
