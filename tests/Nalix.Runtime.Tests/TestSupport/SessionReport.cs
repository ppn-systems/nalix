// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.IO;
using System.Text.Json;
using Nalix.Abstractions;

namespace Nalix.Runtime.Tests.TestSupport;

/// <summary>Reads the JSON report of a session service or store.</summary>
internal static class SessionReport
{
    public static JsonElement Read(IReportable reportable)
    {
        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream))
        {
            reportable.WriteReportData(writer);
        }

        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>The resume attempts, and how many succeeded and failed.</summary>
    public static (long Attempted, long Succeeded, long Failed) Consumes(IReportable service)
    {
        JsonElement report = Read(service);
        return (report.GetProperty("TotalConsumesAttempted").GetInt64(),
            report.GetProperty("TotalConsumesSucceeded").GetInt64(),
            report.GetProperty("TotalConsumesFailed").GetInt64());
    }
}
