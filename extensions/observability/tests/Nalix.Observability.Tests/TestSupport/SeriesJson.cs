// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Observability.Internal.History;

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>Runs a series query and reads one metric's buckets.</summary>
internal static class SeriesJson
{
    internal static (double?[] Average, double?[] Maximum) Query(HistoryRecorder recorder, long from, long to, int points, string metric)
    {
        using BufferLease lease = HistoryQuery.Series(recorder, from, to, points, [metric]);
        using JsonDocument json = JsonDocument.Parse(lease.Memory);
        JsonElement series = json.RootElement.GetProperty("series").GetProperty(metric);
        return (Buckets(series.GetProperty("avg")), Buckets(series.GetProperty("max")));
    }

    internal static double?[] Buckets(JsonElement array)
        => [.. array.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? (double?)null : v.GetDouble())];

    internal static string Text(HistoryRecorder recorder, long from, long to, int points, List<string> metrics)
    {
        using BufferLease lease = HistoryQuery.Series(recorder, from, to, points, metrics);
        return Encoding.UTF8.GetString(lease.Span);
    }
}
