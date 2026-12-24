// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Contracts;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Answers recorded-history queries from the day files.
/// </summary>
/// <remarks>
/// The catalog is answered from the <see cref="HistoryIndex"/>. A series reads, through <see cref="HistoryReader"/>,
/// only the blocks whose times overlap the range and folds their samples into at most <see cref="MaxPoints"/>
/// buckets per metric as they are read. Between queries only the index is kept (positions and names, no values and
/// no answers); a query's own memory is O(metrics × points). One file is open at a time.
/// </remarks>
internal static class HistoryQuery
{
    public const int MaxPoints = 2000;
    public const int MaxMetrics = 32;

    /// <summary>The last millisecond representable as a UTC <see cref="DateTimeOffset"/> (9999-12-31T23:59:59.999Z).</summary>
    public const long MaxUnixMilliseconds = 253_402_300_799_999;
    private const int DefaultPoints = 600;

    private static readonly JsonWriterOptions s_options = new() { Indented = false, SkipValidation = true };

    // Worst-case JSON bytes per bucket: one time value plus avg and max for every metric.
    // A float is written in up to 15 characters (e.g. -1.02125844E-22), and so is a whole number (see WRITE_VALUE),
    // plus the separating comma.
    private const int BytesPerTime = 15;
    private const int BytesPerValue = 16;

    // Figures from MetricValue.WideFrom up are written as whole numbers while they fit in 15 characters; a float
    // would round them.
    private const double MaxWhole = 999_999_999_999_999;
    private const double MinWhole = -99_999_999_999_999;

    // JSON bytes around each metric's name in a series response: quotes, colon, {"avg":[],"max":[]} and a comma (23), rounded up.
    private const int BytesPerMetricFrame = 32;

    /// <summary>
    /// Lowers <paramref name="points"/> so a series response for <paramref name="metricCount"/> metrics stays within
    /// <paramref name="budget"/> bytes even in the worst case (every bucket filled with long numbers), assuming each
    /// name takes at most 64 bytes once encoded. Use the overload taking the names when they may be longer.
    /// </summary>
    public static int FitPoints(int points, int metricCount, int budget)
        => FIT_POINTS(points, metricCount, budget, (long)metricCount * 96);

    /// <summary>
    /// Lowers <paramref name="points"/> so a series response for <paramref name="metrics"/> stays within
    /// <paramref name="budget"/> bytes even in the worst case (every bucket filled with long numbers). Each name is
    /// counted as the writer emits it: a character such as '+' or a non-ASCII letter is escaped to up to six bytes.
    /// </summary>
    public static int FitPoints(int points, IReadOnlyList<string> metrics, int budget)
    {
        long names = 0;
        foreach (string metric in metrics)
        {
            names += JsonEncodedText.Encode(metric).EncodedUtf8Bytes.Length + BytesPerMetricFrame;
        }

        return FIT_POINTS(points, metrics.Count, budget, names);
    }

    private static int FIT_POINTS(int points, int metricCount, int budget, long nameBytes)
    {
        int perBucket = BytesPerTime + (Math.Max(1, metricCount) * 2 * BytesPerValue);
        long fit = Math.Max(2, (budget - 1024 - nameBytes) / perBucket);
        return (int)Math.Clamp(points, 2, Math.Min(fit, MaxPoints));
    }

    /// <summary>Parses a query; returns <see langword="false"/> for malformed JSON, an empty or inverted range, bounds outside [0, <see cref="MaxUnixMilliseconds"/>], or a metric name longer than <see cref="HistoryFormat.MaxNameBytes"/> UTF-8 bytes.</summary>
    public static bool TryParse(ReadOnlySpan<byte> json, out long from, out long to, out int points, out List<string> metrics)
    {
        from = 0;
        to = 0;
        points = DefaultPoints;
        metrics = [];

        try
        {
            Utf8JsonReader reader = new(json, new JsonReaderOptions { MaxDepth = 4 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals(RuntimeObservationHistory.From))
                {
                    _ = reader.Read();
                    from = reader.GetInt64();
                }
                else if (reader.ValueTextEquals(RuntimeObservationHistory.To))
                {
                    _ = reader.Read();
                    to = reader.GetInt64();
                }
                else if (reader.ValueTextEquals(RuntimeObservationHistory.Points))
                {
                    _ = reader.Read();
                    points = Math.Clamp(reader.GetInt32(), 1, MaxPoints);
                }
                else if (reader.ValueTextEquals(RuntimeObservationHistory.Metrics))
                {
                    _ = reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        while (reader.Read() && reader.TokenType == JsonTokenType.String)
                        {
                            if (metrics.Count < MaxMetrics)
                            {
                                // A name longer than any the recorder keeps can never match, and echoing it back as a
                                // series key could push the response past the budget: reject the query.
                                string metric = reader.GetString()!;
                                if (System.Text.Encoding.UTF8.GetByteCount(metric) > HistoryFormat.MaxNameBytes)
                                {
                                    return false;
                                }

                                metrics.Add(metric);
                            }
                        }
                    }
                }
                else
                {
                    _ = reader.Read();
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        // Both bounds must map to a valid UTC day, so the span cannot overflow and day enumeration stays bounded.
        return from >= 0 && to > from && to <= MaxUnixMilliseconds;
    }

    // Worst-case JSON bytes of one catalog day entry: a 10-character date, two 15-digit times, an int sample count and
    // a long file size, with their property names, braces and the separating comma (115 bytes), rounded up.
    private const int MaxDayBytes = 128;

    /// <summary>
    /// Writes the catalog: recorded days overlapping the range and the metrics recorded in them. When the days would
    /// not fit in <paramref name="budget"/>, only the most recent that fit are listed; metric names are then listed
    /// until the budget would be exceeded. Either cut adds <c>"truncated": true</c> to the response.
    /// </summary>
    public static BufferLease Catalog(
        HistoryRecorder recorder, long from, long to, int budget = int.MaxValue, CancellationToken cancellationToken = default)
    {
        using BufferWriter buffer = new(4 * 1024);
        using Utf8JsonWriter writer = new(buffer, s_options);
        SortedSet<string> metrics = new(StringComparer.Ordinal);

        writer.WriteStartObject();
        writer.WriteNumber(RuntimeObservationHistory.Interval, (long)recorder.Interval.TotalMilliseconds);
        writer.WriteStartArray(RuntimeObservationHistory.Days);

        // Every overlapping day used to be listed and only the names were cut, so a long retention made the catalog
        // outgrow the budget (and, past about 1,300 days, the frame). Keep the most recent days that fit, leaving room
        // for the header, the closing tokens and the flag.
        List<(DateOnly Day, string Path)> days = DAYS(recorder, from, to);
        long dayRoom = Math.Max(0, ((long)budget - 256) / MaxDayBytes);
        bool truncated = false;
        if (days.Count > dayRoom)
        {
            days.RemoveRange(0, days.Count - (int)dayRoom);
            truncated = true;
        }

        foreach ((DateOnly day, string path) in days)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using HistoryReader? reader = recorder.Index.Open(path, out HistoryFileIndex file);
            if (reader is null)
            {
                continue;
            }

            foreach (HistoryFileIndex.Column column in file.Columns)
            {
                _ = metrics.Add(column.Name);
            }

            writer.WriteStartObject();
            writer.WriteString("date", day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteNumber(RuntimeObservationHistory.From, file.First);
            writer.WriteNumber(RuntimeObservationHistory.To, file.Last);
            writer.WriteNumber("samples", file.Samples);
            writer.WriteNumber("bytes", reader.Length);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.Flush();

        // Each name costs its encoded UTF-8 length plus quotes and a comma; stop before the budget, keeping room to
        // close. Count the escaped form the writer emits: a character such as '+' or a non-ASCII letter takes up to
        // six bytes, so counting UTF-16 characters let the catalog run past the budget.
        long used = writer.BytesCommitted + 64;
        writer.WriteStartArray(RuntimeObservationHistory.Metrics);
        foreach (string metric in metrics)
        {
            JsonEncodedText encoded = JsonEncodedText.Encode(metric);
            used += encoded.EncodedUtf8Bytes.Length + 3;
            if (used > budget)
            {
                truncated = true;
                break;
            }

            writer.WriteStringValue(encoded);
        }

        writer.WriteEndArray();
        if (truncated)
        {
            writer.WriteBoolean("truncated", true);
        }

        writer.WriteEndObject();
        writer.Flush();
        return buffer.ExtractLease();
    }

    /// <summary>Writes the requested metrics folded into buckets (average and maximum per bucket).</summary>
    public static BufferLease Series(
        HistoryRecorder recorder, long from, long to, int points, List<string> metrics, CancellationToken cancellationToken = default)
    {
        // A name asked for twice would map only its last slot to the column (leaving the first all nulls) and
        // write the same JSON key twice, so each metric is answered once.
        HashSet<string> seen = new(metrics.Count, StringComparer.Ordinal);
        metrics = metrics.FindAll(seen.Add);
        int metricCount = metrics.Count;
        long step = Math.Max(1, (to - from + points - 1) / points);
        int buckets = (int)Math.Min(points, ((to - from) / step) + 1);

        double[] sum = new double[metricCount * buckets];
        double[] max = new double[metricCount * buckets];
        int[] count = new int[metricCount * buckets];
        KnownValues current = new(metricCount);
        Dictionary<string, int> wanted = new(metricCount, StringComparer.Ordinal);
        for (int m = 0; m < metricCount; m++)
        {
            wanted[metrics[m]] = m;
        }

        int[] map = new int[HistoryFormat.MaxColumns];
        foreach ((_, string path) in DAYS(recorder, from, to))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using HistoryReader? reader = recorder.Index.Open(path, out HistoryFileIndex file);
            if (reader is null)
            {
                continue;
            }

            // Column ids and carried values are per file: every day starts from an empty state.
            Array.Fill(map, -1);
            current.Clear();
            int columns = 0;

            for (int b = 0; b < file.Blocks.Length; b++)
            {
                HistoryBlock block = file.Blocks[b];
                if (!block.Overlaps(from, to))
                {
                    continue;
                }

                // The names defined in the blocks passed over still hold. Values do not need them: the block starts
                // with a FULL sample, or is the first of the file.
                while (columns < block.Columns)
                {
                    MAP(file.Columns[columns++], wanted, map);
                }

                if (reader.Position != block.Offset)
                {
                    reader.Seek(block.Offset);
                }

                long end = file.EndOf(b);
                while (reader.Position < end && reader.Next())
                {
                    if (reader.Kind == HistoryFormat.ColumnTag)
                    {
                        MAP(file.Columns[columns++], wanted, map);
                        continue;
                    }

                    recorder.Index.SamplesDecoded++;
                    SampleRecord sample = reader.Sample;
                    current.Apply(in sample, map);

                    long time = sample.Time;
                    if (time < from || time > to)
                    {
                        continue;
                    }

                    int bucket = (int)Math.Min(buckets - 1, (time - from) / step);
                    ReadOnlySpan<MetricValue> known = current.Values;
                    for (int m = 0; m < metricCount; m++)
                    {
                        double value = known[m].Number;
                        if (!known[m].IsKnown)
                        {
                            continue;
                        }

                        int index = (m * buckets) + bucket;
                        sum[index] += value;
                        max[index] = count[index] == 0 ? value : Math.Max(max[index], value);
                        count[index]++;
                    }
                }
            }
        }

        using BufferWriter buffer = new(Math.Max(1024, metricCount * buckets * 24));
        using Utf8JsonWriter writer = new(buffer, s_options);
        writer.WriteStartObject();
        writer.WriteNumber(RuntimeObservationHistory.From, from);
        writer.WriteNumber(RuntimeObservationHistory.To, to);
        writer.WriteNumber(RuntimeObservationHistory.Step, step);
        writer.WriteStartArray(RuntimeObservationHistory.Times);
        for (int b = 0; b < buckets; b++)
        {
            writer.WriteNumberValue(from + (b * step));
        }

        writer.WriteEndArray();
        writer.WriteStartObject(RuntimeObservationHistory.Series);
        for (int m = 0; m < metricCount; m++)
        {
            writer.WriteStartObject(metrics[m]);
            writer.WriteStartArray(RuntimeObservationHistory.Average);
            for (int b = 0; b < buckets; b++)
            {
                int index = (m * buckets) + b;
                if (count[index] == 0)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    WRITE_VALUE(writer, sum[index] / count[index]);
                }
            }

            writer.WriteEndArray();
            writer.WriteStartArray(RuntimeObservationHistory.Maximum);
            for (int b = 0; b < buckets; b++)
            {
                int index = (m * buckets) + b;
                if (count[index] == 0)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    WRITE_VALUE(writer, max[index]);
                }
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.ExtractLease();
    }

    // Points the column of the file at the slot of its metric, when that metric is wanted.
    private static void MAP(HistoryFileIndex.Column column, Dictionary<string, int> wanted, int[] map)
    {
        if (wanted.TryGetValue(column.Name, out int metric) && column.Id < map.Length)
        {
            map[column.Id] = metric;
        }
    }

    private static void WRITE_VALUE(Utf8JsonWriter writer, double value)
    {
        if (value is (>= MetricValue.WideFrom and <= MaxWhole) or (>= MinWhole and <= -MetricValue.WideFrom))
        {
            writer.WriteNumberValue((long)Math.Round(value));
        }
        else
        {
            writer.WriteNumberValue((float)value);
        }
    }

    // Day files whose UTC date overlaps [from, to], oldest first. Enumerates what exists rather than walking
    // the calendar, so an unbounded range costs one directory listing.
    private static List<(DateOnly Day, string Path)> DAYS(HistoryRecorder recorder, long from, long to)
    {
        List<(DateOnly Day, string Path)> days = [];
        HashSet<string> present = new(StringComparer.Ordinal);
        string directory = recorder.Directory;
        if (!Directory.Exists(directory))
        {
            recorder.Index.Retain(present);
            return days;
        }

        DateOnly first = HistoryFormat.DayOf(Math.Max(from, 0));
        DateOnly last = HistoryFormat.DayOf(Math.Max(to, 0));
        foreach (string path in Directory.EnumerateFiles(directory, "*" + HistoryFormat.Extension))
        {
            _ = present.Add(path);
            if (HistoryFormat.TryParseDay(path, out DateOnly day) && day >= first && day <= last)
            {
                days.Add((day, path));
            }
        }

        recorder.Index.Retain(present);
        days.Sort(static (a, b) => a.Day.CompareTo(b.Day));
        return days;
    }
}
