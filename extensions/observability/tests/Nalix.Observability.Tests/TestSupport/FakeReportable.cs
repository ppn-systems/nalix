// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Abstractions;

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>
/// Reportable that writes a JSON object of numeric <see cref="Fields"/> (<c>Value = 1</c> unless a test changes them,
/// a <see langword="null"/> value as JSON <c>null</c>), or throws before writing while <see cref="Throws"/> is set.
/// </summary>
internal sealed class FakeReportable(bool throws = false) : IReportable
{
    public Dictionary<string, double?> Fields { get; } = new(StringComparer.Ordinal) { ["Value"] = 1 };

    public bool Throws { get; set; } = throws;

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
