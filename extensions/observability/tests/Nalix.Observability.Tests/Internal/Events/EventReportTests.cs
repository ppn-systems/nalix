// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nalix.Observability.Internal;
using Nalix.Observability.Internal.Events;

namespace Nalix.Observability.Tests.Internal.Events;

/// <summary>
/// Verifies what <see cref="EventReport"/> gives away of the texts <see cref="EventMemory"/> holds.
/// </summary>
public sealed class EventReportTests
{
    [Fact]
    public void Report_WithAnAddressInEveryText_HidesThemAllAndKeepsTheTextsShort()
    {
        EventMemory memory = new();
        string tail = string.Concat(Enumerable.Repeat(" more", 80));
        memory.Add(
            LogLevel.Error,
            "source 203.0.113.1" + tail,
            "203.0.113.2:5000 went away",
            "App.Failure from 203.0.113.3",
            "App.Failure: lost 203.0.113.4" + tail,
            new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        EventReport report = new(memory);

        string text = report.GenerateReport();
        using BufferWriter buffer = new(4096);
        using (Utf8JsonWriter writer = new(buffer))
        {
            report.WriteReportData(writer);
        }

        Assert.DoesNotContain("203.0.113.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.", Encoding.UTF8.GetString(buffer.WrittenSpan), StringComparison.Ordinal);
        EventMemory.Entry entry = Assert.Single(memory.Take().Recent);
        Assert.InRange(entry.Source.Length, 1, EventMemory.MaxTextLength);
        Assert.InRange(entry.Exception!.Length, 1, EventMemory.MaxTextLength);
    }
}
