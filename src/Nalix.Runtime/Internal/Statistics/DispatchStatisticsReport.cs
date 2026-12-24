// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Nalix.Runtime.Internal.Statistics;

/// <summary>The figures of one handler at the time a report was written.</summary>
internal readonly record struct HandlerReport(
    string Name, ushort OpCode, long TotalExecutions, long HandlerErrors, long Timeouts, long Denied,
    long TotalTicks, long MaxTicks, long? P50Ticks, long? P95Ticks, long? P99Ticks);

/// <summary>
/// The dispatch statistics at the time a report was written. The percentiles cover the recent window only, and are
/// <see langword="null"/> when nothing ran in it.
/// </summary>
internal sealed record DispatchStatisticsReport(
    long HandlerErrors, long Timeouts, long Denied,
    long? P50Ticks, long? P95Ticks, long? P99Ticks,
    double WindowSeconds, HandlerReport[] Handlers)
{
    /// <summary>Gets the rows of the handlers. Rows with the same name get their opcode added to it.</summary>
    public HandlerReport[] Handlers { get; } = WithUniqueNames(Handlers);

    /// <summary>Writes the pipeline totals into the currently open JSON object.</summary>
    public void WritePipelineFields(Utf8JsonWriter writer)
    {
        writer.WriteNumber(nameof(this.HandlerErrors), this.HandlerErrors);
        writer.WriteNumber(nameof(this.Timeouts), this.Timeouts);
        writer.WriteNumber(nameof(this.Denied), this.Denied);
        WritePercentile(writer, "P50TimeMs", this.P50Ticks);
        WritePercentile(writer, "P95TimeMs", this.P95Ticks);
        WritePercentile(writer, "P99TimeMs", this.P99Ticks);
        writer.WriteNumber(nameof(this.WindowSeconds), this.WindowSeconds);
    }

    /// <summary>Writes the <c>Handlers</c> array into the currently open JSON object.</summary>
    public void WriteHandlers(Utf8JsonWriter writer)
    {
        writer.WriteStartArray(nameof(this.Handlers));
        foreach (HandlerReport h in this.Handlers)
        {
            writer.WriteStartObject();
            writer.WriteString("Name", h.Name);
            writer.WriteNumber("OpCode", h.OpCode);
            writer.WriteNumber("TotalExecutions", h.TotalExecutions);
            writer.WriteNumber(nameof(h.HandlerErrors), h.HandlerErrors);
            writer.WriteNumber(nameof(h.Timeouts), h.Timeouts);
            writer.WriteNumber(nameof(h.Denied), h.Denied);
            writer.WriteNumber("AverageTimeMs", ToMilliseconds(h.TotalTicks) / h.TotalExecutions);
            writer.WriteNumber("MaxTimeMs", ToMilliseconds(h.MaxTicks));
            WritePercentile(writer, "P50TimeMs", h.P50Ticks);
            WritePercentile(writer, "P95TimeMs", h.P95Ticks);
            WritePercentile(writer, "P99TimeMs", h.P99Ticks);
            writer.WriteNumber("TotalTimeMs", ToMilliseconds(h.TotalTicks));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>Appends the pipeline totals as lines of the text report.</summary>
    public void AppendPipelineLines(StringBuilder sb)
    {
        CultureInfo culture = CultureInfo.InvariantCulture;
        _ = sb.AppendLine(culture, $"Handler Errors       : {this.HandlerErrors}");
        _ = sb.AppendLine(culture, $"Timeouts             : {this.Timeouts}");
        _ = sb.AppendLine(culture, $"Denied               : {this.Denied}");
        _ = sb.AppendLine(culture, $"Window (s)           : {this.WindowSeconds:F0}");
        _ = sb.AppendLine(culture, $"P50 Time (ms)        : {FormatPercentile(this.P50Ticks)}");
        _ = sb.AppendLine(culture, $"P95 Time (ms)        : {FormatPercentile(this.P95Ticks)}");
        _ = sb.AppendLine(culture, $"P99 Time (ms)        : {FormatPercentile(this.P99Ticks)}");
    }

    /// <summary>Appends the handler table of the text report.</summary>
    public void AppendHandlerTable(StringBuilder sb)
    {
        if (this.Handlers.Length == 0)
        {
            return;
        }

        CultureInfo culture = CultureInfo.InvariantCulture;
        _ = sb.AppendLine();
        _ = sb.AppendLine("Handler Performance:");
        _ = sb.AppendLine(
            "Handler                              | OpCode | Executions | Errors | Timeouts | Denied | " +
            "Avg (ms)   | Max (ms)   | P50 (ms)   | P95 (ms)   | P99 (ms)   | Total (ms)");

        foreach (HandlerReport h in this.Handlers)
        {
            _ = sb.AppendLine(culture,
                $"{h.Name,-36} | 0x{h.OpCode:X4} | {h.TotalExecutions,-10} | {h.HandlerErrors,-6} | {h.Timeouts,-8} | {h.Denied,-6} | " +
                $"{ToMilliseconds(h.TotalTicks) / h.TotalExecutions,-10:F4} | {ToMilliseconds(h.MaxTicks),-10:F4} | " +
                $"{FormatPercentile(h.P50Ticks),-10} | {FormatPercentile(h.P95Ticks),-10} | {FormatPercentile(h.P99Ticks),-10} | " +
                $"{ToMilliseconds(h.TotalTicks):F4}");
        }
    }

    private static HandlerReport[] WithUniqueNames(HandlerReport[] rows)
    {
        Dictionary<string, int> names = new(StringComparer.Ordinal);
        foreach (HandlerReport row in rows)
        {
            names[row.Name] = names.GetValueOrDefault(row.Name) + 1;
        }

        for (int i = 0; i < rows.Length; i++)
        {
            if (names[rows[i].Name] > 1)
            {
                rows[i] = rows[i] with { Name = $"{rows[i].Name} (0x{rows[i].OpCode:X4})" };
            }
        }

        return rows;
    }

    private static void WritePercentile(Utf8JsonWriter writer, string name, long? ticks)
    {
        if (ticks is long value)
        {
            writer.WriteNumber(name, ToMilliseconds(value));
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    private static string FormatPercentile(long? ticks)
        => ticks is long value ? ToMilliseconds(value).ToString("F4", CultureInfo.InvariantCulture) : "-";

    private static double ToMilliseconds(long ticks) => TimeSpan.FromTicks(ticks).TotalMilliseconds;
}
