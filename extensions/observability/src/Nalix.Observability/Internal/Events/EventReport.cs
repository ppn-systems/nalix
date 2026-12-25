// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Nalix.Abstractions;

namespace Nalix.Observability.Internal.Events;

/// <summary>
/// The <c>Events</c> section: what <see cref="EventMemory"/> holds, with every address hidden.
/// </summary>
internal sealed class EventReport(EventMemory memory) : IReportable
{
    public string GenerateReport()
    {
        EventMemory.Snapshot s = memory.Take();

        StringBuilder sb = new(1024);
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] Events:");
        _ = sb.AppendLine(CultureInfo.InvariantCulture,
            $"Critical: {s.Critical} | Errors: {s.Errors} | Warnings: {s.Warnings} | Forgotten groups: {s.ForgottenGroups}");

        foreach (EventMemory.Group group in s.Groups)
        {
            _ = sb.AppendLine(CultureInfo.InvariantCulture,
                $"{group.Count} x {group.Key.Level} [{HIDE(group.Key.Source)}] {HIDE(group.Key.Event)} " +
                $"{HIDE(group.Key.Exception) ?? "-"} (first {group.FirstUtc:O}, last {group.LastUtc:O}): {HIDE(group.LastMessage)}");
        }

        return sb.ToString();
    }

    public void WriteReportData(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        EventMemory.Snapshot s = memory.Take();

        writer.WriteStartObject();
        writer.WriteNumber("Critical", s.Critical);
        writer.WriteNumber("Errors", s.Errors);
        writer.WriteNumber("Warnings", s.Warnings);
        writer.WriteNumber("ForgottenGroups", s.ForgottenGroups);

        // Newest first in both lists: a report that is too large loses the end, which is the oldest.
        writer.WriteStartArray("Groups");
        foreach (EventMemory.Group group in s.Groups)
        {
            writer.WriteStartObject();
            writer.WriteString("Key", group.Serial.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("Level", group.Key.Level.ToString());
            writer.WriteString("Source", HIDE(group.Key.Source));
            writer.WriteString("Event", HIDE(group.Key.Event));
            writer.WriteString("Exception", HIDE(group.Key.Exception));
            writer.WriteNumber("Count", group.Count);
            writer.WriteString("FirstUtc", group.FirstUtc);
            writer.WriteString("LastUtc", group.LastUtc);
            writer.WriteString("LastMessage", HIDE(group.LastMessage));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();

        writer.WriteStartArray("Recent");
        foreach (EventMemory.Entry entry in s.Recent)
        {
            writer.WriteStartObject();
            writer.WriteString("Key", entry.Serial.ToString(CultureInfo.InvariantCulture));
            writer.WriteString("TimeUtc", entry.TimeUtc);
            writer.WriteString("Level", entry.Level.ToString());
            writer.WriteString("Source", HIDE(entry.Source));
            writer.WriteString("Message", HIDE(entry.Message));
            writer.WriteString("Exception", HIDE(entry.Exception));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    private static string? HIDE(string? text) => text is null ? null : AddressText.Hide(text);
}
