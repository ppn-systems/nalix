// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Abstractions;

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>
/// Reportable whose numeric fields a test changes between samples: a <see langword="null"/> value is written as
/// JSON <c>null</c>, and <see cref="Throws"/> makes the whole section fail.
/// </summary>
internal sealed class SwitchableReportable : IReportable
{
    public Dictionary<string, double?> Fields { get; } = new(StringComparer.Ordinal);

    public bool Throws { get; set; }

    public string GenerateReport() => string.Empty;

    public void WriteReportData(Utf8JsonWriter writer)
    {
        if (this.Throws)
        {
            throw new InvalidOperationException("Simulated reportable failure.");
        }

        writer.WriteStartObject();
        foreach ((string name, double? value) in this.Fields)
        {
            if (value is double number)
            {
                writer.WriteNumber(name, number);
            }
            else
            {
                writer.WriteNull(name);
            }
        }

        writer.WriteEndObject();
    }
}
