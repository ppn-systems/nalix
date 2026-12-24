// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using System.Text.Json;
using Xunit;

namespace Nalix.Runtime.Tests.TestSupport;

/// <summary>The relations between the figures of a dispatch report.</summary>
internal static class ReportAssert
{
    /// <summary>Holds for every report, also one written while packets are running.</summary>
    public static void Plausible(JsonElement report)
    {
        JsonElement pipeline = report.GetProperty("PipelineMetrics");
        JsonElement[] handlers = [.. report.GetProperty("Handlers").EnumerateArray()];

        foreach (JsonProperty figure in pipeline.EnumerateObject().Concat(handlers.SelectMany(h => h.EnumerateObject())))
        {
            if (figure.Value.ValueKind == JsonValueKind.Number)
            {
                Assert.True(figure.Value.GetDouble() >= 0, $"{figure.Name} is {figure.Value}");
            }
        }

        foreach (JsonElement handler in handlers)
        {
            Ordered(handler, handler.GetProperty("MaxTimeMs").GetDouble());
        }

        // The inline dispatcher reports no pipeline maximum, so the largest handler maximum stands in for it.
        double max = pipeline.TryGetProperty("MaxTimeMs", out JsonElement value)
            ? value.GetDouble()
            : handlers.Select(h => h.GetProperty("MaxTimeMs").GetDouble()).DefaultIfEmpty(0).Max();
        Ordered(pipeline, max);
    }

    /// <summary>Holds for every report written while nothing is running.</summary>
    public static void AddsUp(JsonElement report)
    {
        Plausible(report);

        JsonElement pipeline = report.GetProperty("PipelineMetrics");
        JsonElement[] handlers = [.. report.GetProperty("Handlers").EnumerateArray()];

        Assert.Equal(0, pipeline.GetProperty("ActiveExecutions").GetInt64());
        foreach (string name in (string[])["TotalExecutions", "HandlerErrors", "Timeouts", "Denied"])
        {
            Assert.Equal(pipeline.GetProperty(name).GetInt64(), handlers.Sum(h => h.GetProperty(name).GetInt64()));
        }
    }

    private static void Ordered(JsonElement figures, double max)
    {
        double p50 = figures.GetProperty("P50TimeMs").GetDouble();
        double p95 = figures.GetProperty("P95TimeMs").GetDouble();
        double p99 = figures.GetProperty("P99TimeMs").GetDouble();

        Assert.True(p50 <= p95 && p95 <= p99 && p99 <= max, $"P50 {p50}, P95 {p95}, P99 {p99}, max {max}");
    }
}
